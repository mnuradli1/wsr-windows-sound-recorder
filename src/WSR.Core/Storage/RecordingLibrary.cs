using System.Text.Json;
using WSR.Core.Models;

namespace WSR.Core.Storage;

public sealed class RecordingLibrary
{
    public RecordingLibrary(string folderPath)
    {
        FolderPath = folderPath;
    }

    public string FolderPath { get; }

    public IReadOnlyList<RecordingItem> LoadRecordings()
    {
        EnsureFolderExists();
        return Directory
            .EnumerateFiles(FolderPath, "*.json", SearchOption.TopDirectoryOnly)
            .Where(path => !Path.GetFileName(path).StartsWith(".", StringComparison.Ordinal))
            .Select(ReadRecordingOrNull)
            .OfType<RecordingItem>()
            .OrderByDescending(item => item.StartedAt)
            .ToList();
    }

    public RecordingItem FinishRecording(
        string temporaryAudioPath,
        string requestedName,
        AudioSource source,
        DateTimeOffset startedAt,
        DateTimeOffset endedAt,
        double? durationSecondsOverride = null,
        int? segmentCount = null)
    {
        EnsureFolderExists();
        var baseName = UniqueBaseName(FileNameSanitizer.SanitizedBaseName(requestedName));
        var extension = Path.GetExtension(temporaryAudioPath);
        if (string.IsNullOrWhiteSpace(extension))
        {
            extension = ".wav";
        }

        var destinationAudioPath = Path.Combine(FolderPath, $"{baseName}{extension}");
        if (!Path.GetFullPath(temporaryAudioPath).Equals(Path.GetFullPath(destinationAudioPath), StringComparison.OrdinalIgnoreCase))
        {
            if (File.Exists(destinationAudioPath))
            {
                File.Delete(destinationAudioPath);
            }

            File.Move(temporaryAudioPath, destinationAudioPath);
        }

        var now = DateTimeOffset.UtcNow;
        var metadata = new RecordingMetadata
        {
            Id = Guid.NewGuid(),
            DisplayName = baseName,
            Source = source,
            AudioFileName = Path.GetFileName(destinationAudioPath),
            StartedAt = startedAt,
            EndedAt = endedAt,
            DurationSeconds = Math.Max(0, durationSecondsOverride ?? (endedAt - startedAt).TotalSeconds),
            CreatedAt = now,
            UpdatedAt = now,
            SegmentCount = segmentCount
        };
        var item = new RecordingItem(metadata, FolderPath);
        WriteMetadata(metadata, item.MetadataPath);
        return item;
    }

    public RecordingItem Rename(RecordingItem recording, string requestedName)
    {
        EnsureFolderExists();
        var baseName = UniqueBaseName(FileNameSanitizer.SanitizedBaseName(requestedName), recording.DisplayName);
        var oldMetadataPath = recording.MetadataPath;
        var newAudioPath = Path.Combine(FolderPath, $"{baseName}{Path.GetExtension(recording.AudioPath)}");
        var newTranscriptPath = Path.Combine(FolderPath, $"{baseName}.transcript.txt");
        var newTranscriptSegmentsPath = Path.Combine(FolderPath, $"{baseName}.transcript.segments.json");
        var newSummaryPath = Path.Combine(FolderPath, $"{baseName}.summary.md");

        MoveIfExists(recording.AudioPath, newAudioPath);
        MoveIfExists(recording.TranscriptPath, newTranscriptPath);
        MoveIfExists(recording.TranscriptSegmentsPath, newTranscriptSegmentsPath);
        MoveIfExists(recording.SummaryPath, newSummaryPath);

        recording.Metadata.DisplayName = baseName;
        recording.Metadata.AudioFileName = Path.GetFileName(newAudioPath);
        recording.Metadata.UpdatedAt = DateTimeOffset.UtcNow;
        var renamed = new RecordingItem(recording.Metadata, FolderPath);
        WriteMetadata(recording.Metadata, renamed.MetadataPath);

        if (!Path.GetFullPath(oldMetadataPath).Equals(Path.GetFullPath(renamed.MetadataPath), StringComparison.OrdinalIgnoreCase) &&
            File.Exists(oldMetadataPath))
        {
            File.Delete(oldMetadataPath);
        }

        return renamed;
    }

    public void Delete(RecordingItem recording)
    {
        foreach (var path in new[]
        {
            recording.AudioPath,
            recording.MetadataPath,
            recording.TranscriptPath,
            recording.TranscriptSegmentsPath,
            recording.SummaryPath
        })
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    public void WriteTranscript(string transcript, RecordingItem recording)
    {
        File.WriteAllText(recording.TranscriptPath, transcript);
    }

    public void WriteTranscriptSegments(IReadOnlyList<TranscriptSegment> segments, RecordingItem recording)
    {
        var json = JsonSerializer.Serialize(segments, JsonDefaults.Options);
        File.WriteAllText(recording.TranscriptSegmentsPath, json);
    }

    public IReadOnlyList<TranscriptSegment> LoadTranscriptSegments(RecordingItem recording)
    {
        if (!File.Exists(recording.TranscriptSegmentsPath))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<TranscriptSegment>>(
                File.ReadAllText(recording.TranscriptSegmentsPath),
                JsonDefaults.Options) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public void WriteSummary(string summary, RecordingItem recording)
    {
        File.WriteAllText(recording.SummaryPath, summary);
    }

    private RecordingItem? ReadRecordingOrNull(string metadataPath)
    {
        try
        {
            var json = File.ReadAllText(metadataPath);
            var metadata = JsonSerializer.Deserialize<RecordingMetadata>(json, JsonDefaults.Options);
            if (metadata is null ||
                string.IsNullOrWhiteSpace(metadata.DisplayName) ||
                string.IsNullOrWhiteSpace(metadata.AudioFileName))
            {
                return null;
            }

            var item = new RecordingItem(metadata, FolderPath);
            return File.Exists(item.AudioPath) ? item : null;
        }
        catch
        {
            return null;
        }
    }

    private void EnsureFolderExists()
    {
        Directory.CreateDirectory(FolderPath);
    }

    private string UniqueBaseName(string requested, string? allowing = null)
    {
        var candidate = requested;
        var index = 2;
        while (!string.Equals(candidate, allowing, StringComparison.OrdinalIgnoreCase) && NameExists(candidate))
        {
            candidate = $"{requested} {index}";
            index += 1;
        }

        return candidate;
    }

    private bool NameExists(string baseName)
    {
        return Directory
            .EnumerateFiles(FolderPath, $"{baseName}.*", SearchOption.TopDirectoryOnly)
            .Any();
    }

    private static void MoveIfExists(string source, string destination)
    {
        if (!File.Exists(source) ||
            Path.GetFullPath(source).Equals(Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (File.Exists(destination))
        {
            File.Delete(destination);
        }

        File.Move(source, destination);
    }

    private static void WriteMetadata(RecordingMetadata metadata, string path)
    {
        var json = JsonSerializer.Serialize(metadata, JsonDefaults.Options);
        File.WriteAllText(path, json);
    }
}
