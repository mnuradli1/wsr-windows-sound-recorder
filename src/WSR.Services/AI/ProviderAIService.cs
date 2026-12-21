using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.Audio;

namespace WSR.Services.AI;

public sealed class ProviderAIService : IAIService
{
    private static readonly TimeSpan TranscriptionTimeout = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan TextRequestTimeout = TimeSpan.FromMinutes(5);
    private const int SummaryChunkLength = 60000;
    private const int MaximumProviderResponseBytes = 64 * 1024 * 1024;
    private const string NeutralUploadBaseName = "wsr-audio";
    private const int MaxTransientAttempts = 3;
    public const long OpenAiMaxUploadBytes = 24L * 1024 * 1024;
    public const double OpenAiMaxChunkDurationSeconds = 1200.0; // 20 minutes (safely below ~1400s limit)

    private readonly HttpClient httpClient;
    private readonly ISecretProvider secretProvider;
    private readonly Func<TimeSpan, CancellationToken, Task> delayAsync;
    private readonly LocalWhisperWorkerClient? localWhisperClient;
    private readonly WhisperModelManager? whisperModelManager;
    private readonly Func<string>? selectedWhisperModelProvider;
    private readonly Func<string, bool>? dualChannelDetector;
    private readonly Func<string?>? customVocabularyProvider;
    private readonly long openAiMaxUploadBytes;
    private readonly double openAiMaxChunkDurationSeconds;

    public ProviderAIService(
        HttpClient? httpClient = null,
        ISecretProvider? secretProvider = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        long openAiMaxUploadBytes = OpenAiMaxUploadBytes,
        double openAiMaxChunkDurationSeconds = OpenAiMaxChunkDurationSeconds,
        LocalWhisperWorkerClient? localWhisperClient = null,
        WhisperModelManager? whisperModelManager = null,
        Func<string>? selectedWhisperModelProvider = null,
        Func<bool>? isLocalOnlyMode = null,
        Func<string, bool>? dualChannelDetector = null,
        Func<string?>? customVocabularyProvider = null)
    {
        this.httpClient = httpClient ?? new HttpClient(new LocalOnlyHttpMessageHandler(isLocalOnlyMode ?? (() => false)))
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        this.secretProvider = secretProvider ?? new InMemorySecretProvider();
        this.delayAsync = delayAsync ?? Task.Delay;
        this.localWhisperClient = localWhisperClient;
        this.whisperModelManager = whisperModelManager;
        this.selectedWhisperModelProvider = selectedWhisperModelProvider;
        this.dualChannelDetector = dualChannelDetector;
        this.customVocabularyProvider = customVocabularyProvider;
        this.openAiMaxUploadBytes = Math.Max(1024, openAiMaxUploadBytes);
        this.openAiMaxChunkDurationSeconds = Math.Max(1, openAiMaxChunkDurationSeconds);
    }

    public Task<TranscribeResponse> TranscribeAsync(string audioPath, AIProvider provider, CancellationToken cancellationToken = default) =>
        TranscribeAsync(audioPath, provider, onProgress: null, cancellationToken);

    public static ApiKeyTestResult ValidateApiKeyFormat(AIProvider provider, string? rawKey)
    {
        if (provider == AIProvider.LocalWhisper)
        {
            return new ApiKeyTestResult(true, "Local Whisper runs offline and does not require an API key.");
        }

        var trimmed = rawKey?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return new ApiKeyTestResult(false, $"Enter a {provider.ToDisplayName()} API key first.");
        }

        if (trimmed.Any(char.IsWhiteSpace))
        {
            return new ApiKeyTestResult(false, $"{provider.ToDisplayName()} API key contains spaces or line breaks. Paste only the key token.");
        }

        if (provider == AIProvider.ElevenLabs)
        {
            // ElevenLabs keys are either legacy 32-char hex or sk_... (51 chars).
            if (trimmed.StartsWith("sk_", StringComparison.OrdinalIgnoreCase) && trimmed.Length != 51)
            {
                return new ApiKeyTestResult(
                    false,
                    $"ElevenLabs key looks incomplete ({trimmed.Length} characters; expected 51 for 'sk_...' keys). Check if a character was missed while copying.");
            }

            if (trimmed.Length < 24)
            {
                return new ApiKeyTestResult(false, $"ElevenLabs key is too short ({trimmed.Length} characters).");
            }
        }
        else if (provider == AIProvider.OpenAI && trimmed.Length < 20)
        {
            return new ApiKeyTestResult(false, $"OpenAI key looks too short ({trimmed.Length} characters).");
        }

        return new ApiKeyTestResult(true, "API key format looks valid.");
    }

    public async Task<ApiKeyTestResult> TestConnectionAsync(
        AIProvider provider,
        string? overrideApiKey = null,
        CancellationToken cancellationToken = default)
    {
        if (provider == AIProvider.LocalWhisper)
        {
            var client = localWhisperClient ?? new LocalWhisperWorkerClient();
            var isHealthy = await client.CheckHealthAsync(cancellationToken).ConfigureAwait(false);
            var modelManager = whisperModelManager ?? new WhisperModelManager();
            var modelId = selectedWhisperModelProvider?.Invoke() ?? "base";
            var modelInstalled = File.Exists(modelManager.GetModelPath(modelId));
            if (!isHealthy)
            {
                return new ApiKeyTestResult(false, "Local Whisper worker health check failed. Ensure WSR.Worker.exe is available.");
            }

            return modelInstalled
                ? new ApiKeyTestResult(true, $"Local Whisper worker is healthy and model '{modelId}' is installed.")
                : new ApiKeyTestResult(false, $"Worker is healthy, but model '{modelId}' is not downloaded yet.");
        }

        var apiKey = (overrideApiKey ?? secretProvider.GetApiKey(provider))?.Trim() ?? "";
        var formatCheck = ValidateApiKeyFormat(provider, apiKey);
        if (!formatCheck.Success)
        {
            return formatCheck;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var request = provider == AIProvider.ElevenLabs
                ? new HttpRequestMessage(HttpMethod.Get, "https://api.elevenlabs.io/v1/user")
                : new HttpRequestMessage(HttpMethod.Get, "https://api.openai.com/v1/models");

            if (provider == AIProvider.ElevenLabs)
            {
                request.Headers.Add("xi-api-key", apiKey);
            }
            else
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            }

            using var response = await httpClient.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return new ApiKeyTestResult(true, $"{provider.ToDisplayName()} API key verified successfully.");
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new ApiKeyTestResult(false, $"{provider.ToDisplayName()} rejected the API key (HTTP {(int)response.StatusCode}). Verify the key and permissions.");
            }

            var detail = ExtractFriendlyProviderError(body);
            return new ApiKeyTestResult(
                false,
                string.IsNullOrWhiteSpace(detail)
                    ? $"{provider.ToDisplayName()} returned HTTP {(int)response.StatusCode}."
                    : $"{provider.ToDisplayName()} check failed (HTTP {(int)response.StatusCode}): {detail}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ApiKeyTestResult(false, $"{provider.ToDisplayName()} connection timed out after 15 seconds.");
        }
        catch (Exception ex)
        {
            return new ApiKeyTestResult(false, $"{provider.ToDisplayName()} connection failed: {ex.Message}");
        }
    }

    private static string? ExtractFriendlyProviderError(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String)
            {
                return msg.GetString();
            }

            if (doc.RootElement.TryGetProperty("detail", out var detail))
            {
                if (detail.ValueKind == JsonValueKind.String)
                {
                    return detail.GetString();
                }

                if (detail.ValueKind == JsonValueKind.Object && detail.TryGetProperty("message", out var nested))
                {
                    return nested.GetString();
                }
            }

            if (doc.RootElement.TryGetProperty("error", out var error) &&
                error.ValueKind == JsonValueKind.Object &&
                error.TryGetProperty("message", out var errMsg))
            {
                return errMsg.GetString();
            }
        }
        catch
        {
        }

        return body.Length > 180 ? body[..180] : body;
    }

    public Task<TranscribeResponse> TranscribeAsync(
        string audioPath,
        AIProvider provider,
        Action<double>? onProgress,
        CancellationToken cancellationToken = default)
    {
        return provider switch
        {
            AIProvider.ElevenLabs => TranscribeWithElevenLabsAsync(audioPath, cancellationToken),
            AIProvider.OpenAI => TranscribeWithOpenAIAsync(audioPath, cancellationToken),
            AIProvider.LocalWhisper => TranscribeWithLocalWhisperAsync(audioPath, onProgress, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null)
        };
    }

    private Task<TranscribeResponse> TranscribeWithLocalWhisperAsync(
        string audioPath,
        Action<double>? onProgress,
        CancellationToken cancellationToken)
    {
        var client = localWhisperClient ?? new LocalWhisperWorkerClient();
        var modelManager = whisperModelManager ?? new WhisperModelManager();
        var modelId = selectedWhisperModelProvider?.Invoke() ?? "base";
        var modelPath = modelManager.GetModelPath(modelId);
        var isDualChannel = dualChannelDetector?.Invoke(audioPath) ?? DetectDualChannelSidecar(audioPath);
        var whisperPrompt = VocabularyPromptBuilder.BuildWhisperInitialPrompt(customVocabularyProvider?.Invoke());
        return client.TranscribeAsync(
            audioPath,
            modelPath,
            dualChannel: isDualChannel,
            onProgress: onProgress,
            cancellationToken: cancellationToken,
            initialPrompt: whisperPrompt);
    }

    private static bool DetectDualChannelSidecar(string audioPath)
    {
        try
        {
            var metadataPath = Path.ChangeExtension(audioPath, ".json");
            if (!File.Exists(metadataPath))
            {
                return false;
            }

            var metadata = JsonSerializer.Deserialize<RecordingMetadata>(File.ReadAllText(metadataPath), JsonDefaults.Options);
            return metadata?.ChannelLayout == RecordingChannelLayout.DualMeRemote;
        }
        catch
        {
            return false;
        }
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
        var apiKey = secretProvider.GetApiKey(AIProvider.OpenAI);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("OPENAI_API_KEY is missing.");
        }

        var model = Environment.GetEnvironmentVariable("OPENAI_SUMMARY_MODEL") ?? "gpt-4.1-mini";
        var response = await SendWithRetryAsync(
            () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/responses");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                request.Content = JsonContent(new
                {
                    model,
                    input
                });
                return request;
            },
            TextRequestTimeout,
            cancellationToken);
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
        var apiKey = secretProvider.GetApiKey(AIProvider.ElevenLabs);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("ELEVENLABS_API_KEY is missing.");
        }

        var response = await SendWithRetryAsync(
            () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Post, "https://api.elevenlabs.io/v1/speech-to-text");
                request.Headers.Add("xi-api-key", apiKey);
                var multipart = new MultipartFormDataContent
                {
                    { new StringContent("scribe_v2"), "model_id" },
                    { new StringContent("true"), "diarize" }
                };
                multipart.Add(FileContent(audioPath), "file", NeutralUploadFileName(audioPath));
                request.Content = multipart;
                return request;
            },
            TranscriptionTimeout,
            cancellationToken);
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
        var apiKey = secretProvider.GetApiKey(AIProvider.OpenAI);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("OPENAI_API_KEY is missing.");
        }

        var fileLength = new FileInfo(audioPath).Length;
        var durationSeconds = TryReadAudioDurationSeconds(audioPath);
        var needsChunking =
            durationSeconds is > 0 &&
            (fileLength > openAiMaxUploadBytes || durationSeconds.Value > openAiMaxChunkDurationSeconds);

        if (!needsChunking)
        {
            if (fileLength > openAiMaxUploadBytes)
            {
                throw new InvalidOperationException(
                    $"Audio file ({fileLength / (1024 * 1024)} MB) exceeds OpenAI's 25 MB upload limit and could not be split into chunks.");
            }

            var singleText = await TranscribeSingleOpenAiFileAsync(audioPath, apiKey, cancellationToken);
            return new TranscribeResponse
            {
                Text = singleText,
                Provider = AIProvider.OpenAI
            };
        }

        var totalSeconds = durationSeconds!.Value;
        var bytesPerSecond = fileLength / Math.Max(1.0, totalSeconds);
        var sizeConstrainedChunkSeconds = bytesPerSecond > 0
            ? Math.Max(30.0, (openAiMaxUploadBytes * 0.85) / bytesPerSecond)
            : openAiMaxChunkDurationSeconds;
        var chunkDurationSeconds = Math.Min(openAiMaxChunkDurationSeconds, sizeConstrainedChunkSeconds);

        var tempDir = TranscriptionAudioPreparer.DefaultTemporaryDirectory();
        Directory.CreateDirectory(tempDir);
        var parts = new List<string>();
        var cursor = 0.0;
        var chunkIndex = 0;

        while (cursor < totalSeconds - 0.05)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var end = Math.Min(totalSeconds, cursor + chunkDurationSeconds);
            var chunkWavPath = Path.Combine(tempDir, $"wsr-chunk-{Guid.NewGuid():N}-{chunkIndex:D3}.wav");
            PreparedAudioUpload? compressedChunk = null;
            try
            {
                var startCapture = cursor;
                var endCapture = end;
                await Task.Run(
                        () => WaveAudioTools.TrimToWave(audioPath, chunkWavPath, startCapture, endCapture),
                        cancellationToken)
                    .ConfigureAwait(false);

                var uploadPath = chunkWavPath;
                try
                {
                    compressedChunk = await AudioUploadCompressor.PrepareAsync(
                            chunkWavPath,
                            tempDir,
                            cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                    uploadPath = compressedChunk.FilePath;
                }
                catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or PlatformNotSupportedException)
                {
                    // Fall back to the trimmed WAV chunk if AAC encoding is unavailable.
                }

                var chunkText = await TranscribeSingleOpenAiFileAsync(uploadPath, apiKey, cancellationToken);
                if (!string.IsNullOrWhiteSpace(chunkText))
                {
                    parts.Add(chunkText.Trim());
                }
            }
            finally
            {
                compressedChunk?.Dispose();
                TryDelete(chunkWavPath);
            }

            cursor = end;
            chunkIndex++;
        }

        var combinedText = string.Join("\n\n", parts);
        if (string.IsNullOrWhiteSpace(combinedText))
        {
            throw new InvalidOperationException("OpenAI returned an empty transcription.");
        }

        return new TranscribeResponse
        {
            Text = combinedText,
            Provider = AIProvider.OpenAI
        };
    }

    private async Task<string> TranscribeSingleOpenAiFileAsync(
        string audioPath,
        string apiKey,
        CancellationToken cancellationToken)
    {
        var response = await SendWithRetryAsync(
            () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/audio/transcriptions");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                var multipart = new MultipartFormDataContent
                {
                    { new StringContent("gpt-4o-transcribe"), "model" }
                };
                var whisperPrompt = VocabularyPromptBuilder.BuildWhisperInitialPrompt(customVocabularyProvider?.Invoke());
                if (!string.IsNullOrWhiteSpace(whisperPrompt))
                {
                    multipart.Add(new StringContent(whisperPrompt), "prompt");
                }
                multipart.Add(FileContent(audioPath), "file", NeutralUploadFileName(audioPath));
                request.Content = multipart;
                return request;
            },
            TranscriptionTimeout,
            cancellationToken);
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

        return text;
    }

    private static double? TryReadAudioDurationSeconds(string audioPath)
    {
        try
        {
            var seconds = WaveAudioTools.ReadDurationSeconds(audioPath);
            return double.IsFinite(seconds) && seconds > 0 ? seconds : null;
        }
        catch
        {
            return null;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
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

    private async Task<ProviderHttpResponse> SendWithRetryAsync(
        Func<HttpRequestMessage> requestFactory,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var request = requestFactory();
                var response = await SendAsync(request, timeout, cancellationToken);
                if (attempt < MaxTransientAttempts && IsTransientStatusCode(response.StatusCode))
                {
                    var backoff = ComputeRetryDelay(attempt, response.RetryAfter);
                    await delayAsync(backoff, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                return response;
            }
            catch (HttpRequestException) when (attempt < MaxTransientAttempts && !cancellationToken.IsCancellationRequested)
            {
                var backoff = ComputeRetryDelay(attempt, retryAfter: null);
                await delayAsync(backoff, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static bool IsTransientStatusCode(HttpStatusCode statusCode) => statusCode is
        HttpStatusCode.RequestTimeout or
        HttpStatusCode.TooManyRequests or
        HttpStatusCode.InternalServerError or
        HttpStatusCode.BadGateway or
        HttpStatusCode.ServiceUnavailable or
        HttpStatusCode.GatewayTimeout;

    private static TimeSpan ComputeRetryDelay(int attempt, TimeSpan? retryAfter)
    {
        if (retryAfter is { } explicitDelay && explicitDelay > TimeSpan.Zero)
        {
            return explicitDelay > TimeSpan.FromSeconds(30)
                ? TimeSpan.FromSeconds(30)
                : explicitDelay;
        }

        var seconds = Math.Min(30, Math.Pow(2, attempt));
        return TimeSpan.FromSeconds(seconds);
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
            var retryAfter = response.Headers.RetryAfter?.Delta;
            return new ProviderHttpResponse(response.StatusCode, response.IsSuccessStatusCode, body, retryAfter);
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
        HttpStatusCode StatusCode,
        bool IsSuccessStatusCode,
        string Body,
        TimeSpan? RetryAfter = null);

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
