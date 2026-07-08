using System.Text.Json;
using System.Text.Json.Serialization;

namespace WSR.Core.Models;

[JsonConverter(typeof(RecordingPauseReasonJsonConverter))]
public enum RecordingPauseReason
{
    Manual,
    SystemSleep
}

public sealed class RecordingPauseReasonJsonConverter : JsonConverter<RecordingPauseReason>
{
    public override RecordingPauseReason Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return (reader.GetString() ?? "") switch
        {
            "manual" => RecordingPauseReason.Manual,
            "systemSleep" => RecordingPauseReason.SystemSleep,
            var value => throw new JsonException($"Unknown pause reason '{value}'.")
        };
    }

    public override void Write(Utf8JsonWriter writer, RecordingPauseReason value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value switch
        {
            RecordingPauseReason.Manual => "manual",
            RecordingPauseReason.SystemSleep => "systemSleep",
            _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
        });
    }
}

public sealed class RecordingSessionManifest
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public AudioSource Source { get; set; }
    public string RequestedName { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public double AccumulatedActiveDuration { get; set; }
    public List<RecordingSessionSegment> CompletedSegments { get; set; } = [];
    public RecordingSessionSegment? ActiveSegment { get; set; }
    public RecordingPauseReason? PauseReason { get; set; }

    public IEnumerable<RecordingSessionSegment> AllSegments =>
        ActiveSegment is null ? CompletedSegments : CompletedSegments.Append(ActiveSegment);

    public void StartActiveSegment(string fileName, DateTimeOffset startedAt)
    {
        ActiveSegment = new RecordingSessionSegment
        {
            FileName = fileName,
            StartedAt = startedAt
        };
        PauseReason = null;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void FinishActiveSegment(DateTimeOffset endedAt, double accumulatedActiveDuration, RecordingPauseReason reason)
    {
        if (ActiveSegment is not null)
        {
            ActiveSegment.EndedAt = endedAt;
            CompletedSegments.Add(ActiveSegment);
        }

        ActiveSegment = null;
        AccumulatedActiveDuration = accumulatedActiveDuration;
        PauseReason = reason;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}

public sealed class RecordingSessionSegment
{
    public string FileName { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
}
