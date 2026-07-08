using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WSR.Core.Models;
using WSR.Core.Storage;

namespace WSR.Services.AI;

public sealed class ProviderAIService : IAIService
{
    private readonly HttpClient httpClient;

    public ProviderAIService(HttpClient? httpClient = null)
    {
        this.httpClient = httpClient ?? new HttpClient
        {
            Timeout = TimeSpan.FromHours(1)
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
            input = $"Summarize this meeting transcript in Markdown with exactly these sections:\n## Brief Summary\n## Key Points\n## Action Items\n\nKeep it concise. If there are no action items, write \"- None\".\n\nTranscript:\n{transcript}"
        });

        using var response = await httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        EnsureSuccess(response, body);

        return new SummarizeResponse
        {
            Markdown = ExtractResponsesOutputText(body)
        };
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
        multipart.Add(FileContent(audioPath), "file", Path.GetFileName(audioPath));
        request.Content = multipart;

        using var response = await httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        EnsureSuccess(response, body);

        var decoded = JsonSerializer.Deserialize<ElevenLabsTranscriptionResponse>(body, JsonDefaults.Options)
            ?? throw new InvalidOperationException("ElevenLabs returned an invalid response.");
        return new TranscribeResponse
        {
            Text = decoded.DiarizedText() ?? decoded.Text,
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
        multipart.Add(FileContent(audioPath), "file", Path.GetFileName(audioPath));
        request.Content = multipart;

        using var response = await httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        EnsureSuccess(response, body);

        using var document = JsonDocument.Parse(body);
        return new TranscribeResponse
        {
            Text = document.RootElement.GetProperty("text").GetString() ?? "",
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

    private static void EnsureSuccess(HttpResponseMessage response, string body)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Provider request failed with HTTP {(int)response.StatusCode}: {body}");
        }
    }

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
