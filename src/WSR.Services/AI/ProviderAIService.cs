using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WSR.Core.Models;
using WSR.Core.Storage;

namespace WSR.Services.AI;

public sealed class ProviderAIService : IAIService
{
    private static readonly TimeSpan TranscriptionTimeout = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan TextRequestTimeout = TimeSpan.FromMinutes(5);
    private const int SummaryChunkLength = 60000;
    private const int MaximumProviderResponseBytes = 64 * 1024 * 1024;
    private const string NeutralUploadBaseName = "wsr-audio";
    private readonly HttpClient httpClient;

    public ProviderAIService(HttpClient? httpClient = null)
    {
        this.httpClient = httpClient ?? new HttpClient
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public Task<TranscribeResponse> TranscribeAsync(string audioPath, AIProvider provider, CancellationToken cancellationToken = default)
    {
        return provider switch
        {
            AIProvider.ElevenLabs => TranscribeWithElevenLabsAsync(audioPath, cancellationToken),
            AIProvider.OpenAI => TranscribeWithOpenAIAsync(audioPath, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null)
        };
    }

    public async Task<SummarizeResponse> SummarizeAsync(string transcript, CancellationToken cancellationToken = default)
    {
        var normalized = transcript.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new InvalidOperationException("Transcript is empty.");
        }

        var chunks = SplitText(normalized, SummaryChunkLength);
        if (chunks.Count == 1)
        {
            return new SummarizeResponse { Markdown = await SummarizeChunkAsync(chunks[0], finalPass: true, cancellationToken) };
        }

        var partials = new List<string>(chunks.Count);
        for (var index = 0; index < chunks.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            partials.Add(await SummarizeChunkAsync(chunks[index], finalPass: false, cancellationToken));
        }

        var combined = string.Join("\n\n", partials);
        return new SummarizeResponse { Markdown = await SummarizeChunkAsync(combined, finalPass: true, cancellationToken) };
    }

    public async Task<string> GenerateTitleAsync(
        string transcript,
        AIProvider provider,
        CancellationToken cancellationToken = default)
    {
        if (provider != AIProvider.OpenAI)
        {
            throw new NotSupportedException($"{provider.ToDisplayName()} does not support automatic title generation.");
        }

        var excerpt = transcript.Trim();
        if (excerpt.Length > 12000)
        {
            excerpt = excerpt[..12000];
        }

        if (string.IsNullOrWhiteSpace(excerpt))
        {
            return "";
        }

        var output = await SendOpenAITextRequestAsync(
            "Create a concise, descriptive title for this meeting transcript. Return only the title, no quotes or punctuation wrapper. Use at most 8 words.\n\nTranscript:\n" + excerpt,
            cancellationToken);
        return output.Trim().Trim('"', '\'', ' ', '.', '\r', '\n');
    }

    private async Task<string> SummarizeChunkAsync(string transcript, bool finalPass, CancellationToken cancellationToken)
    {
        var instruction = finalPass
            ? "Summarize this meeting transcript or set of partial summaries in Markdown with exactly these sections:\n## Brief Summary\n## Key Points\n## Action Items\n\nKeep it concise. If there are no action items, write \"- None\"."
            : "Summarize this transcript chunk concisely. Preserve decisions, facts, names, and action items so a later pass can combine it.";
        return await SendOpenAITextRequestAsync($"{instruction}\n\nContent:\n{transcript}", cancellationToken);
    }

    private async Task<string> SendOpenAITextRequestAsync(string input, CancellationToken cancellationToken)
    {
        var apiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("OPENAI_API_KEY is missing.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/responses");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Content = JsonContent(new
        {
            model = Environment.GetEnvironmentVariable("OPENAI_SUMMARY_MODEL") ?? "gpt-4.1-mini",
            input
        });

        var response = await SendAsync(request, TextRequestTimeout, cancellationToken);
        var body = response.Body;
        EnsureSuccess(response, body);
        var output = ExtractResponsesOutputText(body);
        if (string.IsNullOrWhiteSpace(output))
        {
            throw new InvalidOperationException("OpenAI returned a successful response without any text.");
        }

        return output;
    }

    private async Task<TranscribeResponse> TranscribeWithElevenLabsAsync(string audioPath, CancellationToken cancellationToken)
    {
        var apiKey = Environment.GetEnvironmentVariable("ELEVENLABS_API_KEY");
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("ELEVENLABS_API_KEY is missing.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.elevenlabs.io/v1/speech-to-text");
        request.Headers.Add("xi-api-key", apiKey);
        using var multipart = new MultipartFormDataContent
        {
            { new StringContent("scribe_v2"), "model_id" },
            { new StringContent("true"), "diarize" }
        };
        multipart.Add(FileContent(audioPath), "file", NeutralUploadFileName(audioPath));
        request.Content = multipart;

        var response = await SendAsync(request, TranscriptionTimeout, cancellationToken);
        var body = response.Body;
        EnsureSuccess(response, body);

        var decoded = JsonSerializer.Deserialize<ElevenLabsTranscriptionResponse>(body, JsonDefaults.Options)
            ?? throw new InvalidOperationException("ElevenLabs returned an invalid response.");
        var text = decoded.DiarizedText() ?? decoded.Text;
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidOperationException("ElevenLabs returned an empty transcription.");
        }

        return new TranscribeResponse
        {
            Text = text,
            Provider = AIProvider.ElevenLabs,
            LanguageCode = decoded.LanguageCode,
            Segments = decoded.Segments()
        };
    }

    private async Task<TranscribeResponse> TranscribeWithOpenAIAsync(string audioPath, CancellationToken cancellationToken)
    {
        var apiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("OPENAI_API_KEY is missing.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/audio/transcriptions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var multipart = new MultipartFormDataContent
        {
            { new StringContent("gpt-4o-transcribe"), "model" }
        };
        multipart.Add(FileContent(audioPath), "file", NeutralUploadFileName(audioPath));
        request.Content = multipart;

        var response = await SendAsync(request, TranscriptionTimeout, cancellationToken);
        var body = response.Body;
        EnsureSuccess(response, body);

        using var document = JsonDocument.Parse(body);
        var text = document.RootElement.TryGetProperty("text", out var textElement)
            ? textElement.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidOperationException("OpenAI returned an empty transcription.");
        }

        return new TranscribeResponse
        {
            Text = text,
            Provider = AIProvider.OpenAI
        };
    }

    private static StreamContent FileContent(string audioPath)
    {
        var content = new StreamContent(File.OpenRead(audioPath));
        content.Headers.ContentType = new MediaTypeHeaderValue(ContentTypeFor(audioPath));
        return content;
    }

    private static string ContentTypeFor(string audioPath)
    {
        return Path.GetExtension(audioPath).ToLowerInvariant() switch
        {
            ".wav" => "audio/wav",
            ".mp3" => "audio/mpeg",
            ".m4a" => "audio/mp4",
            _ => "application/octet-stream"
        };
    }

    private static string NeutralUploadFileName(string audioPath)
    {
        var extension = Path.GetExtension(audioPath).ToLowerInvariant();
        return extension is ".wav" or ".mp3" or ".m4a"
            ? $"{NeutralUploadBaseName}{extension}"
            : NeutralUploadBaseName;
    }

    private static StringContent JsonContent<T>(T value)
    {
        return new StringContent(JsonSerializer.Serialize(value, JsonDefaults.Options), Encoding.UTF8, "application/json");
    }

    private static string ExtractResponsesOutputText(string body)
    {
        using var document = JsonDocument.Parse(body);
        var parts = new List<string>();
        if (!document.RootElement.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
        {
            return "";
        }

        foreach (var item in output.EnumerateArray())
        {
            if (!item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var contentItem in content.EnumerateArray())
            {
                if (contentItem.TryGetProperty("text", out var textElement))
                {
                    var text = textElement.GetString();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        parts.Add(text);
                    }
                }
            }
        }

        return string.Join("\n", parts);
    }

    private async Task<ProviderHttpResponse> SendAsync(
        HttpRequestMessage request,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            using var response = await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeoutSource.Token);
            var body = await ReadResponseBodyAsync(response.Content, timeoutSource.Token);
            return new ProviderHttpResponse(response.StatusCode, response.IsSuccessStatusCode, body);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The provider did not respond within {timeout.TotalMinutes:0} minutes.");
        }
    }

    private static async Task<string> ReadResponseBodyAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > MaximumProviderResponseBytes)
        {
            throw new InvalidDataException(
                $"The provider response exceeded the {MaximumProviderResponseBytes / (1024 * 1024)} MB safety limit.");
        }

        await using var input = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        while (true)
        {
            var read = await input.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > MaximumProviderResponseBytes)
            {
                throw new InvalidDataException(
                    $"The provider response exceeded the {MaximumProviderResponseBytes / (1024 * 1024)} MB safety limit.");
            }

            buffer.Write(chunk, 0, read);
        }

        var body = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
        return body.Length > 0 && body[0] == '\uFEFF' ? body[1..] : body;
    }

    private static IReadOnlyList<string> SplitText(string text, int maximumLength)
    {
        if (text.Length <= maximumLength)
        {
            return [text];
        }

        var chunks = new List<string>();
        var offset = 0;
        while (offset < text.Length)
        {
            var length = Math.Min(maximumLength, text.Length - offset);
            if (offset + length < text.Length)
            {
                var breakAt = text.LastIndexOf('\n', offset + length - 1, length);
                if (breakAt > offset + maximumLength / 2)
                {
                    length = breakAt - offset + 1;
                }
            }

            chunks.Add(text.Substring(offset, length));
            offset += length;
        }

        return chunks;
    }

    private static void EnsureSuccess(ProviderHttpResponse response, string body)
    {
        if (!response.IsSuccessStatusCode)
        {
            var detail = SafeProviderError(body);
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(detail)
                    ? $"Provider request failed with HTTP {(int)response.StatusCode}."
                    : $"Provider request failed with HTTP {(int)response.StatusCode}: {detail}");
        }
    }

    private static string SafeProviderError(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "";
        }

        string value;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            value = root.TryGetProperty("error", out var error)
                ? error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var message)
                    ? message.GetString() ?? ""
                    : error.ToString()
                : root.TryGetProperty("detail", out var detail)
                    ? detail.ToString()
                    : "";
        }
        catch
        {
            value = body;
        }

        value = string.Join(" ", value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return value.Length <= 500 ? value : value[..500] + "…";
    }

    private sealed record ProviderHttpResponse(
        System.Net.HttpStatusCode StatusCode,
        bool IsSuccessStatusCode,
        string Body);

    private sealed class ElevenLabsTranscriptionResponse
    {
        public string Text { get; set; } = "";

        [JsonPropertyName("language_code")]
        public string? LanguageCode { get; set; }

        public List<ElevenLabsWord>? Words { get; set; }

        public string? DiarizedText()
        {
            var segments = Segments();
            if (segments.Count == 0)
            {
                return null;
            }

            return string.Join("\n\n", segments.Select(segment => $"{segment.Speaker}:\n{segment.Text}"));
        }

        public List<TranscriptSegment> Segments()
        {
            if (Words is null || Words.Count == 0)
            {
                return [];
            }

            var labels = new Dictionary<string, string>();
            var segments = new List<TranscriptSegment>();
            foreach (var word in Words)
            {
                if (string.IsNullOrWhiteSpace(word.Text) || string.IsNullOrWhiteSpace(word.SpeakerId))
                {
                    continue;
                }

                if (!labels.TryGetValue(word.SpeakerId, out var speaker))
                {
                    speaker = $"Speaker {labels.Count + 1}";
                    labels[word.SpeakerId] = speaker;
                }

                var trimmed = word.Text.Trim();
                if (segments.Count > 0 && segments[^1].Speaker == speaker)
                {
                    segments[^1].Text = AppendToken(segments[^1].Text, word.Text);
                    segments[^1].EndTime = word.End ?? segments[^1].EndTime;
                }
                else
                {
                    segments.Add(new TranscriptSegment
                    {
                        Speaker = speaker,
                        StartTime = word.Start,
                        EndTime = word.End,
                        Text = trimmed
                    });
                }
            }

            return segments.Where(segment => !string.IsNullOrWhiteSpace(segment.Text)).ToList();
        }

        private static string AppendToken(string existing, string token)
        {
            if (string.IsNullOrEmpty(existing))
            {
                return token;
            }

            if (string.IsNullOrEmpty(token))
            {
                return existing;
            }

            var first = token[0];
            var last = existing[^1];
            var needsSpace = !char.IsWhiteSpace(first)
                && !char.IsWhiteSpace(last)
                && !".,!?:;%)]}".Contains(first)
                && !"([{".Contains(last);
            return needsSpace ? $"{existing} {token}" : $"{existing}{token}";
        }
    }

    private sealed class ElevenLabsWord
    {
        public string Text { get; set; } = "";

        [JsonPropertyName("speaker_id")]
        public string? SpeakerId { get; set; }

        public double? Start { get; set; }
        public double? End { get; set; }
    }
}
