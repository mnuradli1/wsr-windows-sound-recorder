using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WSR.Core.Models;
using WSR.Core.Storage;

namespace WSR.Services.AI;

public sealed record MeetingCitation(
    Guid RecordingId,
    string RecordingTitle,
    double TimestampSeconds,
    string DisplayLabel);

public sealed record ScopedMeetingContext(
    Guid RecordingId,
    string DisplayName,
    DateTimeOffset StartedAt,
    string Excerpt);

public sealed record ScopedQuestionPreview(
    string EndpointHost,
    bool IsLocalLoopback,
    int MeetingCount,
    int TotalCharacters,
    IReadOnlyList<string> IncludedRecordingNames);

public static class SummaryPromptTemplates
{
    public static string BuildInstruction(SummaryTemplateKind template, string? customPrompt = null) => template switch
    {
        SummaryTemplateKind.OneOnOne =>
            "Summarize this 1:1 meeting transcript in Markdown with sections:\n## Wins & Updates\n## Feedback & Blockers\n## Career / Support\n## Action Items\nIf none, write \"- None\".",
        SummaryTemplateKind.Standup =>
            "Summarize this standup transcript in Markdown with sections:\n## Completed\n## Planned Next\n## Blockers\n## Action Items\nKeep each bullet under 15 words.",
        SummaryTemplateKind.Interview =>
            "Summarize this interview transcript in Markdown with sections:\n## Candidate Overview\n## Strengths\n## Concerns & Open Questions\n## Next Steps",
        SummaryTemplateKind.TechDesign =>
            "Summarize this technical design review in Markdown with sections:\n## Architecture & Decisions\n## Tradeoffs & Risks\n## Open Questions\n## Action Items",
        SummaryTemplateKind.Custom when !string.IsNullOrWhiteSpace(customPrompt) =>
            customPrompt.Trim(),
        _ =>
            "Summarize this meeting transcript in Markdown with exactly these sections:\n## Brief Summary\n## Key Points\n## Action Items\n\nKeep it concise. If there are no action items, write \"- None\"."
    };
}

/// <summary>
/// Unified OpenAI-compatible /v1/chat/completions client covering OpenAI,
/// local Ollama (http://localhost:11434/v1), LM Studio (http://localhost:1234/v1),
/// Groq, and OpenRouter through a single minimal implementation.
/// </summary>
public sealed class OpenAICompatibleChatProvider
{
    private readonly HttpClient httpClient;

    public OpenAICompatibleChatProvider(HttpClient? httpClient = null)
    {
        this.httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
    }

    public async Task<string> SummarizeAsync(
        string transcript,
        string baseUrl,
        string model,
        string? apiKey,
        SummaryTemplateKind template = SummaryTemplateKind.General,
        string? customPrompt = null,
        CancellationToken cancellationToken = default,
        string? additionalInstruction = null,
        string? manualNotes = null,
        string? vocabularyContext = null)
    {
        var normalized = transcript?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new InvalidOperationException("Transcript is empty.");
        }

        var instruction = SummaryPromptTemplates.BuildInstruction(template, customPrompt);
        if (!string.IsNullOrWhiteSpace(additionalInstruction))
        {
            instruction = $"{instruction}\n\nAdditional user instruction:\n{additionalInstruction.Trim()}";
        }

        var systemPrompt = "You are a concise, accurate meeting notes assistant.";
        if (!string.IsNullOrWhiteSpace(vocabularyContext))
        {
            systemPrompt = $"{systemPrompt} {vocabularyContext.Trim()}";
        }

        var userPromptBuilder = new StringBuilder();
        userPromptBuilder.AppendLine(instruction);
        if (!string.IsNullOrWhiteSpace(manualNotes))
        {
            userPromptBuilder.AppendLine();
            userPromptBuilder.AppendLine("User's Live Rough Meeting Notes (HIGH PRIORITY — preserve and weave every decision, number, and follow-up from these notes into the final structured summary, enriched by the full transcript):");
            userPromptBuilder.AppendLine(manualNotes.Trim());
        }

        userPromptBuilder.AppendLine();
        userPromptBuilder.AppendLine("Transcript:");
        userPromptBuilder.Append(normalized);

        return await CompleteChatAsync(
            baseUrl,
            model,
            apiKey,
            systemPrompt: systemPrompt,
            userPrompt: userPromptBuilder.ToString(),
            cancellationToken);
    }

    public async Task<string> SuggestSmartTitleAsync(
        string transcript,
        string baseUrl,
        string model,
        string? apiKey,
        CancellationToken cancellationToken = default,
        string? vocabularyContext = null)
    {
        var excerpt = (transcript ?? "").Trim();
        if (string.IsNullOrWhiteSpace(excerpt))
        {
            return "";
        }

        if (excerpt.Length > 8000)
        {
            excerpt = excerpt[..8000];
        }

        try
        {
            var sysPrompt = "Generate a crisp, descriptive meeting title (3 to 7 words) in the same language as the transcript. Return ONLY the title without quotes or trailing period.";
            if (!string.IsNullOrWhiteSpace(vocabularyContext))
            {
                sysPrompt = $"{sysPrompt} {vocabularyContext.Trim()}";
            }

            var raw = await CompleteChatAsync(
                baseUrl,
                model,
                apiKey,
                systemPrompt: sysPrompt,
                userPrompt: excerpt,
                cancellationToken).ConfigureAwait(false);
            var cleaned = raw.Trim().Trim('"', '\'', ' ', '.', ':', '\r', '\n');
            if (!string.IsNullOrWhiteSpace(cleaned))
            {
                return cleaned.Length > 72 ? cleaned[..72].Trim() : cleaned;
            }
        }
        catch
        {
            // Fall back to deterministic extractive title below when offline or endpoint unavailable.
        }

        return SuggestHeuristicTitle(excerpt);
    }

    public static string SuggestHeuristicTitle(string transcript)
    {
        if (string.IsNullOrWhiteSpace(transcript))
        {
            return "";
        }

        var lines = transcript
            .Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => Regex.Replace(l.Trim(), @"^(?:Speaker\s+\d+|Me|Remote|You)\s*:\s*", "", RegexOptions.IgnoreCase).Trim())
            .Select(l => l.TrimStart('#', '-', '*', ' '))
            .Where(l => l.Length >= 12)
            .ToList();

        var candidate = lines.FirstOrDefault() ?? transcript.Trim();
        var words = Regex.Matches(candidate, @"[\p{L}\p{N}][-\p{L}\p{N}'']*")
            .Select(m => m.Value)
            .Take(6)
            .ToList();
        if (words.Count == 0)
        {
            return "";
        }

        var title = string.Join(' ', words);
        return char.ToUpperInvariant(title[0]) + title[1..];
    }

    public async Task<string> TransformNoteTextAsync(
        string text,
        string action,
        string? transcriptContext,
        string baseUrl,
        string model,
        string? apiKey,
        string? vocabularyContext = null,
        CancellationToken cancellationToken = default)
    {
        var sourceText = text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(sourceText))
        {
            throw new InvalidOperationException("Enter or select note text first before running an AI transform.");
        }

        var instruction = action.ToLowerInvariant() switch
        {
            "expand" => "Expand and enrich these rough meeting notes into clear, well-structured bullet points using supporting facts from the transcript context (if provided). Do not invent facts.",
            "concise" => "Rewrite the following notes to be sharper, clearer, and more concise while preserving every number, decision, and owner.",
            "translate_id" => "Translate the following meeting notes naturally into professional Indonesian, preserving Markdown formatting and checkboxes.",
            "translate_en" => "Translate the following meeting notes naturally into professional English, preserving Markdown formatting and checkboxes.",
            "tasks" => "Extract every actionable task from the following notes as a clean Markdown checklist using '- [ ] ' bullets.",
            _ => "Improve clarity and structure of the following notes while preserving all facts."
        };

        var systemPrompt = "You are a precise note-taking assistant. Return ONLY the transformed Markdown text without preamble.";
        if (!string.IsNullOrWhiteSpace(vocabularyContext))
        {
            systemPrompt = $"{systemPrompt} {vocabularyContext.Trim()}";
        }

        var userPrompt = new StringBuilder();
        userPrompt.AppendLine(instruction);
        userPrompt.AppendLine();
        userPrompt.AppendLine("Notes:");
        userPrompt.AppendLine(sourceText);
        if (!string.IsNullOrWhiteSpace(transcriptContext))
        {
            var excerpt = transcriptContext.Length > 10_000 ? transcriptContext[..10_000] : transcriptContext;
            userPrompt.AppendLine();
            userPrompt.AppendLine("Transcript context:");
            userPrompt.Append(excerpt);
        }

        return await CompleteChatAsync(
            baseUrl,
            model,
            apiKey,
            systemPrompt,
            userPrompt.ToString(),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<ApiKeyTestResult> TestEndpointAsync(
        string baseUrl,
        string? apiKey,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var uri = NormalizeCompletionsUri(baseUrl);
            var modelsUri = new Uri(uri.ToString().Replace("/chat/completions", "/models", StringComparison.OrdinalIgnoreCase));
            using var request = new HttpRequestMessage(HttpMethod.Get, modelsUri);
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            using var response = await httpClient.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return new ApiKeyTestResult(true, $"Connected to LLM endpoint ({modelsUri.Host}).");
            }

            return new ApiKeyTestResult(false, $"LLM endpoint ({modelsUri.Host}) returned HTTP {(int)response.StatusCode}.");
        }
        catch (Exception ex)
        {
            return new ApiKeyTestResult(false, $"LLM endpoint check failed: {ex.Message}");
        }
    }

    public static ScopedQuestionPreview BuildQuestionPreview(
        string baseUrl,
        IReadOnlyList<ScopedMeetingContext> meetings)
    {
        var uri = NormalizeCompletionsUri(baseUrl);
        return new ScopedQuestionPreview(
            uri.Host,
            LocalOnlyHttpMessageHandler.IsLoopbackUri(uri),
            meetings.Count,
            meetings.Sum(m => m.Excerpt.Length),
            meetings.Select(m => m.DisplayName).ToList());
    }

    public async Task<string> AskScopedMeetingsAsync(
        string question,
        IReadOnlyList<ScopedMeetingContext> meetings,
        string baseUrl,
        string model,
        string? apiKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(question);
        if (meetings is null || meetings.Count == 0)
        {
            throw new InvalidOperationException("Select at least one meeting recording to query.");
        }

        var contextBuilder = new StringBuilder();
        foreach (var meeting in meetings)
        {
            contextBuilder.AppendLine($"### {meeting.DisplayName} ({meeting.StartedAt:yyyy-MM-dd HH:mm})");
            contextBuilder.AppendLine(meeting.Excerpt.Trim());
            contextBuilder.AppendLine();
        }

        return await CompleteChatAsync(
            baseUrl,
            model,
            apiKey,
            systemPrompt: "Answer the user's question strictly from the provided meeting excerpts. Whenever you cite a decision or fact, include an inline citation formatted as [Recording Title · HH:MM:SS] (or [Recording Title · MM:SS] if under 1 hour). If the answer is not in the excerpts, say so clearly.",
            userPrompt: $"Meetings:\n{contextBuilder}\nQuestion:\n{question.Trim()}",
            cancellationToken);
    }

    public async Task<IReadOnlyList<RecordingChapter>> GenerateChaptersAsync(
        string transcript,
        IReadOnlyList<TranscriptSegment> segments,
        double durationSeconds,
        string baseUrl,
        string model,
        string? apiKey,
        CancellationToken cancellationToken = default)
    {
        var input = BuildTimestampedTranscript(transcript, segments);
        if (string.IsNullOrWhiteSpace(input))
        {
            return [];
        }

        if (input.Length > 36_000)
        {
            input = input[..36_000];
        }

        var response = await CompleteChatAsync(
            baseUrl,
            model,
            apiKey,
            systemPrompt: "Divide this meeting into 4 to 10 logical topic chapters. Return ONLY one chapter per line formatted strictly as: [HH:MM:SS] Short Chapter Title",
            userPrompt: $"Total Duration: {TimeSpan.FromSeconds(Math.Max(0, durationSeconds)):hh\\:mm\\:ss}\n\nTranscript:\n{input}",
            cancellationToken).ConfigureAwait(false);

        var parsed = ParseChaptersFromText(response, durationSeconds);
        return parsed.Count > 0 ? parsed : GenerateHeuristicChapters(segments, durationSeconds);
    }

    public static IReadOnlyList<RecordingChapter> ParseChaptersFromText(string text, double maxDurationSeconds)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var chapters = new List<RecordingChapter>();
        var regex = new Regex(@"^\s*(?:[-*]\s*)?\[?(?<ts>(?:\d{1,2}:)?\d{1,2}:\d{2})\]?\s*[-–—:·]?\s*(?<title>.+)$", RegexOptions.Multiline);
        foreach (Match match in regex.Matches(text))
        {
            if (!TryParseTimestampSeconds(match.Groups["ts"].Value, out var seconds))
            {
                continue;
            }

            var title = match.Groups["title"].Value.Trim().Trim('*', '"', '\'');
            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            if (maxDurationSeconds > 0)
            {
                seconds = Math.Clamp(seconds, 0, maxDurationSeconds);
            }

            chapters.Add(new RecordingChapter { TimestampSeconds = seconds, Title = title });
        }

        return chapters
            .OrderBy(c => c.TimestampSeconds)
            .GroupBy(c => (int)c.TimestampSeconds)
            .Select(g => g.First())
            .ToList();
    }

    public static IReadOnlyList<RecordingChapter> GenerateHeuristicChapters(
        IReadOnlyList<TranscriptSegment> segments,
        double durationSeconds)
    {
        if (segments is null || segments.Count == 0 || durationSeconds <= 60)
        {
            return [];
        }

        var bucketSeconds = durationSeconds >= 3600 ? 600.0 : 180.0;
        var chapters = new List<RecordingChapter>();
        double nextBucket = 0;
        var chapterIndex = 1;
        foreach (var seg in segments.Where(s => s.StartTime.HasValue && !string.IsNullOrWhiteSpace(s.Text)))
        {
            var start = seg.StartTime!.Value;
            if (start < nextBucket)
            {
                continue;
            }

            var words = seg.Text.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(6);
            var snippet = string.Join(' ', words);
            chapters.Add(new RecordingChapter
            {
                TimestampSeconds = start,
                Title = string.IsNullOrWhiteSpace(snippet) ? $"Part {chapterIndex}" : snippet
            });
            chapterIndex++;
            nextBucket = start + bucketSeconds;
            if (chapters.Count >= 12)
            {
                break;
            }
        }

        return chapters;
    }

    public static IReadOnlyList<MeetingCitation> ParseCitations(
        string answer,
        IReadOnlyList<ScopedMeetingContext> meetings)
    {
        if (string.IsNullOrWhiteSpace(answer) || meetings is null || meetings.Count == 0)
        {
            return [];
        }

        var results = new List<MeetingCitation>();
        var regex = new Regex(@"\[(?<title>[^\]·|]+?)\s*[·|]\s*(?<ts>(?:\d{1,2}:)?\d{1,2}:\d{2})\]");
        foreach (Match match in regex.Matches(answer))
        {
            var title = match.Groups["title"].Value.Trim();
            if (!TryParseTimestampSeconds(match.Groups["ts"].Value, out var seconds))
            {
                continue;
            }

            var matchedMeeting = meetings.FirstOrDefault(m =>
                string.Equals(m.DisplayName, title, StringComparison.OrdinalIgnoreCase) ||
                m.DisplayName.Contains(title, StringComparison.OrdinalIgnoreCase) ||
                title.Contains(m.DisplayName, StringComparison.OrdinalIgnoreCase));
            if (matchedMeeting is null)
            {
                continue;
            }

            var tsLabel = TimeSpan.FromSeconds(seconds).TotalHours >= 1
                ? TimeSpan.FromSeconds(seconds).ToString(@"hh\:mm\:ss")
                : TimeSpan.FromSeconds(seconds).ToString(@"mm\:ss");
            results.Add(new MeetingCitation(
                matchedMeeting.RecordingId,
                matchedMeeting.DisplayName,
                seconds,
                $"{matchedMeeting.DisplayName} · {tsLabel}"));
        }

        return results
            .DistinctBy(c => (c.RecordingId, (int)c.TimestampSeconds))
            .ToList();
    }

    private static string BuildTimestampedTranscript(string transcript, IReadOnlyList<TranscriptSegment> segments)
    {
        if (segments is { Count: > 0 } && segments.Any(s => s.StartTime.HasValue))
        {
            var sb = new StringBuilder();
            foreach (var s in segments.Where(s => !string.IsNullOrWhiteSpace(s.Text)))
            {
                var ts = TimeSpan.FromSeconds(Math.Max(0, s.StartTime ?? 0));
                var speaker = string.IsNullOrWhiteSpace(s.Speaker) ? "" : $"{s.Speaker}: ";
                sb.AppendLine($"[{ts:hh\\:mm\\:ss}] {speaker}{s.Text.Trim()}");
            }

            return sb.ToString();
        }

        return transcript?.Trim() ?? "";
    }

    public static bool TryParseTimestampSeconds(string value, out double seconds)
    {
        seconds = 0;
        var parts = value.Trim().Split(':');
        if (parts.Length == 2 &&
            int.TryParse(parts[0], out var m) &&
            int.TryParse(parts[1], out var s))
        {
            seconds = m * 60 + s;
            return true;
        }

        if (parts.Length == 3 &&
            int.TryParse(parts[0], out var h) &&
            int.TryParse(parts[1], out var min) &&
            int.TryParse(parts[2], out var sec))
        {
            seconds = h * 3600 + min * 60 + sec;
            return true;
        }

        return false;
    }

    public async Task<string> CompleteChatAsync(
        string baseUrl,
        string model,
        string? apiKey,
        string systemPrompt,
        string userPrompt,
        CancellationToken cancellationToken = default)
    {
        var endpoint = NormalizeCompletionsUri(baseUrl);
        if (string.IsNullOrWhiteSpace(model))
        {
            throw new InvalidOperationException("A chat model name is required.");
        }

        if (!LocalOnlyHttpMessageHandler.IsLoopbackUri(endpoint) && string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException($"An API key is required for remote endpoint '{endpoint.Host}'.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        }

        var payload = new
        {
            model = model.Trim(),
            messages = new[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userPrompt }
            }
        };
        request.Content = new StringContent(
            JsonSerializer.Serialize(payload, JsonDefaults.Options),
            Encoding.UTF8,
            "application/json");

        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Chat provider request failed with HTTP {(int)response.StatusCode}.");
        }

        var content = ExtractChatCompletionContent(body);
        if (string.IsNullOrWhiteSpace(content))
        {
            throw new InvalidOperationException("The chat provider returned an empty response.");
        }

        return content.Trim();
    }

    public static Uri NormalizeCompletionsUri(string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || !Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var parsed))
        {
            throw new InvalidOperationException("A valid absolute HTTP(S) endpoint URL is required.");
        }

        if (parsed.Scheme is not ("http" or "https"))
        {
            throw new InvalidOperationException("Only HTTP and HTTPS endpoints are supported.");
        }

        var trimmed = parsed.AbsoluteUri.TrimEnd('/');
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            return new Uri(trimmed);
        }

        return new Uri($"{trimmed}/chat/completions");
    }

    private static string ExtractChatCompletionContent(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0)
        {
            return "";
        }

        var first = choices[0];
        if (first.TryGetProperty("message", out var message) &&
            message.TryGetProperty("content", out var content))
        {
            return content.GetString() ?? "";
        }

        return "";
    }
}
