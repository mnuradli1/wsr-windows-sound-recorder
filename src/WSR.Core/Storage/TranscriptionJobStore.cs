using System.Text.Json;
using WSR.Core.Models;

namespace WSR.Core.Storage;

public sealed class TranscriptionJobStore
{
    public TranscriptionJobStore(string folderPath)
    {
        FolderPath = folderPath;
    }

    public string FolderPath { get; }

    public string PathFor(Guid recordingId) => Path.Combine(FolderPath, $".transcription-{recordingId}.json");

    public void Save(TranscriptionJob job)
    {
        Directory.CreateDirectory(FolderPath);
        var json = JsonSerializer.Serialize(job, JsonDefaults.Options);
        File.WriteAllText(PathFor(job.RecordingID), json);
    }

    public TranscriptionJob? LoadIfExists(Guid recordingId)
    {
        var path = PathFor(recordingId);
        if (!File.Exists(path))
        {
            return null;
        }

        return JsonSerializer.Deserialize<TranscriptionJob>(File.ReadAllText(path), JsonDefaults.Options);
    }

    public IReadOnlyList<TranscriptionJob> LoadAll()
    {
        Directory.CreateDirectory(FolderPath);
        return Directory
            .EnumerateFiles(FolderPath, ".transcription-*.json", SearchOption.TopDirectoryOnly)
            .Select(ReadOrNull)
            .OfType<TranscriptionJob>()
            .OrderByDescending(job => job.UpdatedAt)
            .ToList();
    }

    public void Delete(Guid recordingId)
    {
        var path = PathFor(recordingId);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static TranscriptionJob? ReadOrNull(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<TranscriptionJob>(File.ReadAllText(path), JsonDefaults.Options);
        }
        catch
        {
            return null;
        }
    }
}

