using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using WSR.Core.Models;
using WSR.Core.Storage;

namespace WSR.Services.AI;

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
        CancellationToken cancellationToken = default)
    {
        var normalized = transcript?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new InvalidOperationException("Transcript is empty.");
        }

        var instruction = SummaryPromptTemplates.BuildInstruction(template, customPrompt);
        return await CompleteChatAsync(
            baseUrl,
            model,
            apiKey,
            systemPrompt: "You are a concise, accurate meeting notes assistant.",
            userPrompt: $"{instruction}\n\nTranscript:\n{normalized}",
            cancellationToken);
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
            systemPrompt: "Answer the user's question strictly from the provided meeting excerpts. Cite recording titles when stating decisions or facts. If the answer is not in the excerpts, say so clearly.",
            userPrompt: $"Meetings:\n{contextBuilder}\nQuestion:\n{question.Trim()}",
            cancellationToken);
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
