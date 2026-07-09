using System.Text.Json;
using System.Text.Json.Serialization;

namespace WSR.Core.Models;

[JsonConverter(typeof(TranscriptionJobStatusJsonConverter))]
public enum TranscriptionJobStatus
{
    Queued,
    Running,
    Completed,
    Failed,
    Cancelled
}

public static class TranscriptionJobStatusExtensions
{
    public static string ToWireValue(this TranscriptionJobStatus status) => status switch
    {
        TranscriptionJobStatus.Queued => "queued",
        TranscriptionJobStatus.Running => "running",
        TranscriptionJobStatus.Completed => "completed",
        TranscriptionJobStatus.Failed => "failed",
        TranscriptionJobStatus.Cancelled => "cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null)
    };

    public static TranscriptionJobStatus FromWireValue(string value) => value switch
    {
        "queued" => TranscriptionJobStatus.Queued,
        "running" => TranscriptionJobStatus.Running,
        "completed" => TranscriptionJobStatus.Completed,
        "failed" => TranscriptionJobStatus.Failed,
        "cancelled" => TranscriptionJobStatus.Cancelled,
        _ => throw new JsonException($"Unknown transcription status '{value}'.")
    };
}

public sealed class TranscriptionJobStatusJsonConverter : JsonConverter<TranscriptionJobStatus>
{
    public override TranscriptionJobStatus Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return TranscriptionJobStatusExtensions.FromWireValue(reader.GetString() ?? "");
    }

    public override void Write(Utf8JsonWriter writer, TranscriptionJobStatus value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToWireValue());
    }
}

public sealed class TranscriptionJob
{
    public Guid RecordingID { get; set; }
    public string RecordingName { get; set; } = "";
    public string AudioFileName { get; set; } = "";
    public AIProvider Provider { get; set; }
    public TranscriptionJobStatus Status { get; set; }
    public int AttemptCount { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? TranscriptFileName { get; set; }
    public string? ErrorMessage { get; set; }
    public bool ReplacingExistingTranscript { get; set; }
    public double? TrimStartSeconds { get; set; }
    public double? TrimEndSeconds { get; set; }

    public static TranscriptionJob Queue(
        RecordingItem recording,
        AIProvider provider,
        bool replacingExistingTranscript,
        int previousAttemptCount = 0,
        double? trimStartSeconds = null,
        double? trimEndSeconds = null)
    {
        var now = DateTimeOffset.UtcNow;
        var normalizedTrimStart = trimStartSeconds is > 0 ? trimStartSeconds : null;
        var normalizedTrimEnd = trimEndSeconds is > 0 && trimEndSeconds < recording.DurationSeconds - 0.1 ? trimEndSeconds : null;
        return new TranscriptionJob
        {
            RecordingID = recording.Id,
            RecordingName = recording.DisplayName,
            AudioFileName = Path.GetFileName(recording.AudioPath),
            Provider = provider,
            Status = TranscriptionJobStatus.Queued,
            AttemptCount = previousAttemptCount + 1,
            StartedAt = now,
            UpdatedAt = now,
            ReplacingExistingTranscript = replacingExistingTranscript,
            TrimStartSeconds = normalizedTrimStart,
            TrimEndSeconds = normalizedTrimEnd
        };
    }

    public void MarkRunning()
    {
        Status = TranscriptionJobStatus.Running;
        StartedAt = DateTimeOffset.UtcNow;
        UpdatedAt = StartedAt;
        CompletedAt = null;
        ErrorMessage = null;
    }

    public void MarkCompleted(string transcriptFileName)
    {
        Status = TranscriptionJobStatus.Completed;
        UpdatedAt = DateTimeOffset.UtcNow;
        CompletedAt = UpdatedAt;
        TranscriptFileName = transcriptFileName;
        ErrorMessage = null;
    }

    public void MarkFailed(string message)
    {
        Status = TranscriptionJobStatus.Failed;
        UpdatedAt = DateTimeOffset.UtcNow;
        ErrorMessage = message;
        CompletedAt = null;
    }
}
