using WSR.Core.Models;

namespace WSR.Core.Storage;

public sealed class RecordingSessionManifestStore
{
    public RecordingSessionManifestStore(string folderPath)
    {
        FolderPath = StoragePath.NormalizeRoot(folderPath);
    }

    public string FolderPath { get; }

    public string PathFor(Guid id)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("A recording session must have a non-empty ID.", nameof(id));
        }

        return Path.Combine(FolderPath, $".session-{id}.json");
    }

    public void Save(RecordingSessionManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (!IsValidManifest(manifest))
        {
            throw new InvalidDataException("The recording session manifest contains an invalid segment path.");
        }

        StorageFile.WriteJson(PathFor(manifest.Id), manifest);
    }

    public IReadOnlyList<RecordingSessionManifest> LoadAll()
    {
        Directory.CreateDirectory(FolderPath);
        var manifests = Directory
            .EnumerateFiles(FolderPath, ".session-*.json", SearchOption.TopDirectoryOnly)
            .Select(ReadOrNull)
            .OfType<RecordingSessionManifest>()
            .ToList();
        var duplicateIds = manifests
            .GroupBy(manifest => manifest.Id)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet();
        return manifests
            .Where(manifest => !duplicateIds.Contains(manifest.Id))
            .OrderBy(manifest => manifest.StartedAt)
            .ToList();
    }

    public void Delete(RecordingSessionManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        StorageFile.Delete(PathFor(manifest.Id));
    }

    private static RecordingSessionManifest? ReadOrNull(string path)
    {
        if (!TryParseManifestId(path, out var expectedId))
        {
            return null;
        }

        bool IsValidForPath(RecordingSessionManifest manifest) =>
            manifest.Id == expectedId && IsValidManifest(manifest);
        return StorageFile.TryReadJson<RecordingSessionManifest>(path, out var manifest, IsValidForPath)
            ? manifest
            : null;
    }

    private static bool IsValidManifest(RecordingSessionManifest manifest)
    {
        if (manifest.Id == Guid.Empty || manifest.CompletedSegments is null)
        {
            return false;
        }

        return manifest.CompletedSegments.All(IsValidSegment) &&
               (manifest.ActiveSegment is null || IsValidSegment(manifest.ActiveSegment));
    }

    private static bool IsValidSegment(RecordingSessionSegment segment)
    {
        return segment is not null &&
               StoragePath.IsSimpleName(segment.FileName) &&
               (string.IsNullOrWhiteSpace(segment.MicrophoneFileName) ||
                StoragePath.IsSimpleName(segment.MicrophoneFileName)) &&
               (string.IsNullOrWhiteSpace(segment.SystemFileName) ||
                StoragePath.IsSimpleName(segment.SystemFileName));
    }

    private static bool TryParseManifestId(string path, out Guid id)
    {
        const string prefix = ".session-";
        const string suffix = ".json";
        var fileName = Path.GetFileName(path);
        if (!fileName.StartsWith(prefix, StringComparison.Ordinal) ||
            !fileName.EndsWith(suffix, StringComparison.Ordinal))
        {
            id = Guid.Empty;
            return false;
        }

        return Guid.TryParse(fileName[prefix.Length..^suffix.Length], out id) && id != Guid.Empty;
    }
}
