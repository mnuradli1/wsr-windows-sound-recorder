namespace WSR.Core.Models;

public enum RecordingChannelLayout
{
    Standard,
    DualMeRemote
}

public enum CloudSyncStatus
{
    LocalOnly,
    Syncing,
    Synced,
    OffloadedToCloud
}

public sealed class RecordingChapter
{
    public double TimestampSeconds { get; set; }
    public string Title { get; set; } = "";
    public string? Summary { get; set; }
}

public sealed class RecordingBookmark
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public double TimestampSeconds { get; set; }
    public string Label { get; set; } = "";
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class RecordingMetadata
{
    public const string CurrentSchema = "wsr.recording";
    public const int MinimumSupportedSchemaVersion = 1;
    public const int CurrentSchemaVersion = 2;

    public string Schema { get; set; } = CurrentSchema;
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>
    /// Immutable, application-owned base name used for every persisted recording
    /// artifact. Older metadata does not contain this value and is migrated on the
    /// next explicit write.
    /// </summary>
    public string? StorageKey { get; set; }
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
    public RecordingChannelLayout ChannelLayout { get; set; } = RecordingChannelLayout.Standard;
    public List<RecordingBookmark>? Bookmarks { get; set; }
    public List<RecordingChapter>? Chapters { get; set; }
    public List<string>? Tags { get; set; }
    public bool IsFavorite { get; set; }
    public CloudSyncStatus CloudSyncStatus { get; set; } = CloudSyncStatus.LocalOnly;
    public string? CloudAudioObjectKey { get; set; }
    public DateTimeOffset? CloudSyncedAt { get; set; }
    public bool IsAudioOffloaded { get; set; }
    public string? ManualNotes { get; set; }
    public bool IsNoteOnly { get; set; }
    public string? FolderName { get; set; }
    public bool IsPinned { get; set; }
}

public sealed class RecordingItem
{
    public RecordingItem(RecordingMetadata metadata, string folderPath)
    {
        Metadata = metadata;
        FolderPath = folderPath;
        HasTranscript = File.Exists(TranscriptPath);
        HasTranscriptSegments = File.Exists(TranscriptSegmentsPath);
        HasSummary = File.Exists(SummaryPath);
        HasLocalAudio = File.Exists(AudioPath);
    }

    public RecordingMetadata Metadata { get; }
    public string FolderPath { get; }
    public Guid Id => Metadata.Id;
    public string DisplayName => Metadata.DisplayName;
    public AudioSource Source => Metadata.Source;
    public DateTimeOffset StartedAt => Metadata.StartedAt;
    public double DurationSeconds => Metadata.DurationSeconds;
    public bool IsRecovered => Metadata.RecoveredAt.HasValue;
    public bool IsImported => Metadata.ImportedAt.HasValue;
    public bool HasTranscript { get; }
    public bool HasTranscriptSegments { get; }
    public bool HasSummary { get; }
    public bool HasLocalAudio { get; }
    public bool IsAudioOffloaded => Metadata.IsAudioOffloaded && !HasLocalAudio;
    public bool IsNoteOnly => Metadata.IsNoteOnly && !HasLocalAudio;
    public bool IsPinned => Metadata.IsPinned;
    public string FolderName => Metadata.FolderName?.Trim() ?? "";
    public bool HasFolder => !string.IsNullOrWhiteSpace(FolderName);
    public bool HasManualNotes => !string.IsNullOrWhiteSpace(Metadata.ManualNotes);
    public bool IsDualChannel => Metadata.ChannelLayout == RecordingChannelLayout.DualMeRemote;
    public CloudSyncStatus CloudSyncStatus => IsAudioOffloaded
        ? CloudSyncStatus.OffloadedToCloud
        : Metadata.CloudSyncStatus;
    public bool IsCloudSynced => CloudSyncStatus is CloudSyncStatus.Synced or CloudSyncStatus.OffloadedToCloud;
    public string CloudSyncBadgeText => CloudSyncStatus switch
    {
        CloudSyncStatus.OffloadedToCloud => "R2 Cloud",
        CloudSyncStatus.Synced => "R2",
        CloudSyncStatus.Syncing => "Syncing",
        _ => ""
    };
    public string TagsDisplay => Metadata.Tags is { Count: > 0 }
        ? string.Join(" ", Metadata.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.StartsWith('#') ? t : $"#{t}"))
        : "";
    public bool HasTags => !string.IsNullOrEmpty(TagsDisplay);
    public string? SearchMatchSnippet { get; set; }
    public double? SearchMatchTimestampSeconds { get; set; }
    public bool HasSearchMatchSnippet => !string.IsNullOrWhiteSpace(SearchMatchSnippet);
    public string? RecoveryNote => Metadata.RecoveryNote;

    public string StorageKey => string.IsNullOrWhiteSpace(Metadata.StorageKey)
        ? DisplayName
        : Metadata.StorageKey;
    public bool UsesImmutableStorage => !string.IsNullOrWhiteSpace(Metadata.StorageKey);

    public string AudioPath => Path.Combine(FolderPath, Metadata.AudioFileName);
    public string MetadataPath => Path.Combine(FolderPath, $"{StorageKey}.json");
    public string TranscriptPath => Path.Combine(FolderPath, $"{StorageKey}.transcript.txt");
    public string TranscriptSegmentsPath => Path.Combine(FolderPath, $"{StorageKey}.transcript.segments.json");
    public string SummaryPath => Path.Combine(FolderPath, $"{StorageKey}.summary.md");
}
