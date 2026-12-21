using WSR.Core.Models;

namespace WSR.Services.AI;

public interface IAIService
{
    Task<TranscribeResponse> TranscribeAsync(string audioPath, AIProvider provider, CancellationToken cancellationToken = default);
    Task<TranscribeResponse> TranscribeAsync(
        string audioPath,
        AIProvider provider,
        Action<double>? onProgress,
        CancellationToken cancellationToken = default) =>
        TranscribeAsync(audioPath, provider, cancellationToken);
    Task<SummarizeResponse> SummarizeAsync(string transcript, CancellationToken cancellationToken = default);
    Task<string> GenerateTitleAsync(
        string transcript,
        AIProvider provider,
        CancellationToken cancellationToken = default);
    Task<ApiKeyTestResult> TestConnectionAsync(
        AIProvider provider,
        string? overrideApiKey = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new ApiKeyTestResult(true, $"{provider.ToDisplayName()} connection check skipped."));
}
