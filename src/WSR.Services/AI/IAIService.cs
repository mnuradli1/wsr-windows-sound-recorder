using WSR.Core.Models;

namespace WSR.Services.AI;

public interface IAIService
{
    Task<TranscribeResponse> TranscribeAsync(string audioPath, AIProvider provider, CancellationToken cancellationToken = default);
    Task<SummarizeResponse> SummarizeAsync(string transcript, CancellationToken cancellationToken = default);
}

