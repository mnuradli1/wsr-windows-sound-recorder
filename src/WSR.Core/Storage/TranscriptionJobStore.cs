using WSR.Core.Models;

namespace WSR.Core.Storage;

public sealed class TranscriptionJobStore
{
    private const string FilePrefix = ".transcription-";
    private const string FileSuffix = ".json";

    public TranscriptionJobStore(string folderPath)
    {
        FolderPath = StoragePath.NormalizeRoot(folderPath);
    }

    public string FolderPath { get; }

    /// <summary>
    /// Returns the persistence path for a job ID. Older WSR releases used the
    /// recording ID in this position; those files are migrated by LoadAll.
    /// </summary>
    public string PathFor(Guid jobId) => Path.Combine(FolderPath, $"{FilePrefix}{jobId}{FileSuffix}");

    public void Save(TranscriptionJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (job.Id == Guid.Empty)
        {
            job.Id = Guid.NewGuid();
        }

        if (!IsValidJob(job))
        {
            throw new InvalidDataException("The transcription job contains an invalid recording file name.");
        }

        StorageFile.WriteJson(PathFor(job.Id), job);
    }

    public TranscriptionJob? LoadIfExists(Guid recordingId)
    {
        return LoadAll()
            .Where(job => job.RecordingID == recordingId)
            .OrderByDescending(job => job.UpdatedAt)
            .FirstOrDefault();
    }

    public IReadOnlyList<TranscriptionJob> LoadAll()
    {
        Directory.CreateDirectory(FolderPath);
        var persistedJobs = Directory
            .EnumerateFiles(FolderPath, $"{FilePrefix}*{FileSuffix}", SearchOption.TopDirectoryOnly)
            .ToList()
            .Select(ReadOrNull)
            .OfType<PersistedJob>()
            .ToList();

        var jobGroups = persistedJobs
            .GroupBy(item => item.Job.Id)
            .ToList();
        var canonicalJobs = new List<TranscriptionJob>(jobGroups.Count);
        foreach (var group in jobGroups)
        {
            var winner = group
                .OrderByDescending(item => item.Job.UpdatedAt)
                .First();
            MigrateToJobIdPath(group, winner);
            canonicalJobs.Add(winner.Job);
        }

        return canonicalJobs
            .OrderByDescending(job => job.UpdatedAt)
            .ToList();
    }

    public void Delete(Guid recordingId)
    {
        Directory.CreateDirectory(FolderPath);
        var matchingJobs = Directory
            .EnumerateFiles(FolderPath, $"{FilePrefix}*{FileSuffix}", SearchOption.TopDirectoryOnly)
            .ToList()
            .Select(ReadOrNull)
            .OfType<PersistedJob>()
            .Where(item => item.Job.RecordingID == recordingId)
            .ToList();

        foreach (var item in matchingJobs)
        {
            StorageFile.Delete(item.Path);
            var canonicalPath = PathFor(item.Job.Id);
            if (!StoragePath.PathsEqual(item.Path, canonicalPath))
            {
                StorageFile.Delete(canonicalPath);
            }
        }
    }

    private static PersistedJob? ReadOrNull(string path)
    {
        return StorageFile.TryReadJson<TranscriptionJob>(path, out var job, IsValidJob)
            ? new PersistedJob(path, job!)
            : null;
    }

    private void MigrateToJobIdPath(IEnumerable<PersistedJob> copies, PersistedJob winner)
    {
        var canonicalPath = PathFor(winner.Job.Id);
        var copyList = copies.ToList();
        if (!StoragePath.PathsEqual(winner.Path, canonicalPath))
        {
            // Write first and only then remove the legacy file. A crash at either
            // point leaves at least one complete copy, and duplicate IDs are folded
            // during the next load.
            StorageFile.WriteJson(canonicalPath, winner.Job);
        }

        foreach (var copy in copyList.Where(copy => !StoragePath.PathsEqual(copy.Path, canonicalPath)))
        {
            StorageFile.Delete(copy.Path);
        }
    }

    private static bool IsValidJob(TranscriptionJob job)
    {
        return job.Id != Guid.Empty &&
               job.RecordingID != Guid.Empty &&
               StoragePath.IsSimpleName(job.AudioFileName) &&
               (string.IsNullOrWhiteSpace(job.TranscriptFileName) ||
                StoragePath.IsSimpleName(job.TranscriptFileName));
    }

    private sealed record PersistedJob(string Path, TranscriptionJob Job);
}
