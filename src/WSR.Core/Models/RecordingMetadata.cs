namespace WSR.Core.Models;

public sealed class RecordingMetadata
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string DisplayName { get; set; } = "";
    public AudioSource Source { get; set; }
    public string AudioFileName { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset EndedAt { get; set; }
    public double DurationSeconds { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? RecoveredAt { get; set; }
    public string? RecoveryNote { get; set; }
    public int? SegmentCount { get; set; }
    public DateTimeOffset? ImportedAt { get; set; }
}

public sealed class RecordingItem
{
    public RecordingItem(RecordingMetadata metadata, string folderPath)
    {
        Metadata = metadata;
        FolderPath = folderPath;
    }

    public RecordingMetadata Metadata { get; }
    public string FolderPath { get; }
    public Guid Id => Metadata.Id;
    public string DisplayName => Metadata.DisplayName;
    public AudioSource Source => Metadata.Source;
    public DateTimeOffset StartedAt => Metadata.StartedAt;
    public double DurationSeconds => Metadata.DurationSeconds;

    public string AudioPath => Path.Combine(FolderPath, Metadata.AudioFileName);
    public string MetadataPath => Path.Combine(FolderPath, $"{DisplayName}.json");
    public string TranscriptPath => Path.Combine(FolderPath, $"{DisplayName}.transcript.txt");
    public string TranscriptSegmentsPath => Path.Combine(FolderPath, $"{DisplayName}.transcript.segments.json");
    public string SummaryPath => Path.Combine(FolderPath, $"{DisplayName}.summary.md");
}

