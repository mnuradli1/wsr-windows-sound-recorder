using System.Text.Json;
using WSR.Core.Models;

namespace WSR.Core.Storage;

public sealed class RecordingSessionManifestStore
{
    public RecordingSessionManifestStore(string folderPath)
    {
        FolderPath = folderPath;
    }

    public string FolderPath { get; }

    public string PathFor(Guid id) => Path.Combine(FolderPath, $".session-{id}.json");

    public void Save(RecordingSessionManifest manifest)
    {
        Directory.CreateDirectory(FolderPath);
        var json = JsonSerializer.Serialize(manifest, JsonDefaults.Options);
        File.WriteAllText(PathFor(manifest.Id), json);
    }

    public IReadOnlyList<RecordingSessionManifest> LoadAll()
    {
        Directory.CreateDirectory(FolderPath);
        return Directory
            .EnumerateFiles(FolderPath, ".session-*.json", SearchOption.TopDirectoryOnly)
            .Select(ReadOrNull)
            .OfType<RecordingSessionManifest>()
            .OrderBy(manifest => manifest.StartedAt)
            .ToList();
    }

    public void Delete(RecordingSessionManifest manifest)
    {
        var path = PathFor(manifest.Id);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static RecordingSessionManifest? ReadOrNull(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<RecordingSessionManifest>(File.ReadAllText(path), JsonDefaults.Options);
        }
        catch
        {
            return null;
        }
    }
}

