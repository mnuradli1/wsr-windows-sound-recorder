using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.Audio;

namespace WSR.Services.Recording;

public enum RecordingRecoveryStatus
{
    Recovered,
    Failed,
    CommittedCleanup,
    NoAudioCleanup
}

public sealed record RecordingRecoveryItemResult
{
    public RecordingRecoveryItemResult(
        Guid sessionId,
        string requestedName,
        RecordingRecoveryStatus status,
        RecordingItem? recording = null,
        string? errorMessage = null,
        IReadOnlyList<string>? warnings = null)
    {
        SessionId = sessionId;
        RequestedName = requestedName;
        Status = status;
        Recording = recording;
        ErrorMessage = errorMessage;
        Warnings = warnings ?? [];
    }

    public Guid SessionId { get; }
    public string RequestedName { get; }
    public RecordingRecoveryStatus Status { get; }
    public RecordingItem? Recording { get; }
    public string? ErrorMessage { get; }
    public IReadOnlyList<string> Warnings { get; }
    public bool IsRecovered => Status == RecordingRecoveryStatus.Recovered;
}

public sealed record RecordingRecoveryBatchResult(IReadOnlyList<RecordingRecoveryItemResult> Items)
{
    public int RecoveredCount => Items.Count(item => item.Status == RecordingRecoveryStatus.Recovered);
    public int FailedCount => Items.Count(item => item.Status == RecordingRecoveryStatus.Failed);
    public int CleanupCount => Items.Count(item => item.Status == RecordingRecoveryStatus.CommittedCleanup);
    public int NoAudioCleanupCount => Items.Count(item => item.Status == RecordingRecoveryStatus.NoAudioCleanup);
    public IReadOnlyList<RecordingRecoveryItemResult> Failures =>
        Items.Where(item => item.Status == RecordingRecoveryStatus.Failed).ToList();
}

/// <summary>
/// Rebuilds recordings left behind by an interrupted capture process. Session
/// artifacts are retained until the recording metadata and committed manifest
/// have both been durably published.
/// </summary>
public sealed class RecordingRecoveryService
{
    private const string RecoveryNotePrefix = "Recovered from an interrupted recording session.";

    private readonly RecordingLibrary library;
    private readonly RecordingSessionManifestStore sessionStore;
    private readonly TimeProvider timeProvider;
    private readonly StringComparer pathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    public RecordingRecoveryService(
        RecordingLibrary library,
        RecordingSessionManifestStore sessionStore,
        TimeProvider? timeProvider = null)
    {
        this.library = library ?? throw new ArgumentNullException(nameof(library));
        this.sessionStore = sessionStore ?? throw new ArgumentNullException(nameof(sessionStore));
        this.timeProvider = timeProvider ?? TimeProvider.System;

        if (!PathsEqual(library.FolderPath, sessionStore.FolderPath))
        {
            throw new ArgumentException("The recording library and session store must use the same folder.");
        }
    }

    public async Task<RecordingRecoveryBatchResult> RecoverPendingAsync(
        CancellationToken cancellationToken = default)
    {
        var results = new List<RecordingRecoveryItemResult>();
        foreach (var manifest in sessionStore.LoadAll().OrderBy(manifest => manifest.StartedAt))
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(await RecoverAsync(manifest, cancellationToken).ConfigureAwait(false));
        }

        return new RecordingRecoveryBatchResult(results);
    }

    public async Task<RecordingRecoveryItemResult> RecoverAsync(
        RecordingSessionManifest manifest,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var warnings = new List<string>();

        try
        {
            if (manifest.State == RecordingSessionState.Committed)
            {
                CleanupCommittedSession(manifest, warnings);
                return Result(manifest, RecordingRecoveryStatus.CommittedCleanup, warnings: warnings);
            }

            var existingRecording = FindPreviouslyRecoveredRecording(manifest);
            if (existingRecording is not null)
            {
                CommitAndCleanup(manifest, warnings);
                return Result(
                    manifest,
                    RecordingRecoveryStatus.Recovered,
                    existingRecording,
                    warnings: warnings);
            }

            var knownArtifacts = CollectKnownArtifacts(manifest);
            if (!knownArtifacts.Any(File.Exists))
            {
                sessionStore.Delete(manifest);
                warnings.Add("Removed an interrupted session manifest because no audio artifact remained.");
                return Result(
                    manifest,
                    RecordingRecoveryStatus.NoAudioCleanup,
                    warnings: warnings);
            }

            cancellationToken.ThrowIfCancellationRequested();
            manifest.MarkFinalizing();
            if (manifest.FinalRecordingId is null || manifest.FinalRecordingId == Guid.Empty)
            {
                manifest.FinalRecordingId = Guid.NewGuid();
            }

            // Persist the destination ID before publishing audio/metadata. If the
            // process exits after FinishRecording, the next run can identify the
            // already committed library item without relying on its display name.
            sessionStore.Save(manifest);

            var recoveryArtifacts = knownArtifacts;
            var recoveredSegments = new List<string>();
            var orderedSegments = manifest.AllSegments
                .OrderBy(segment => segment.StartedAt)
                .ToList();
            for (var index = 0; index < orderedSegments.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var segment = orderedSegments[index];
                var segmentPath = ResolveArtifactPath(segment.FileName)
                    ?? throw new InvalidDataException("A recording segment has no file name.");

                if (TryPrepareWave(segmentPath))
                {
                    recoveredSegments.Add(segmentPath);
                    continue;
                }

                var priorRebuiltSegmentPath = RebuiltSegmentPath(manifest.Id, index);
                if (TryPrepareWave(priorRebuiltSegmentPath))
                {
                    recoveryArtifacts.Add(priorRebuiltSegmentPath);
                    recoveredSegments.Add(priorRebuiltSegmentPath);
                    continue;
                }

                var microphonePath = FindUsableChannelArtifact(
                    segment.MicrophoneFileName,
                    segment.FileName,
                    RecoveryChannel.Microphone,
                    recoveryArtifacts);
                var systemPath = FindUsableChannelArtifact(
                    segment.SystemFileName,
                    segment.FileName,
                    RecoveryChannel.System,
                    recoveryArtifacts);
                var tracks = new[] { microphonePath, systemPath }
                    .OfType<string>()
                    .Distinct(pathComparer)
                    .ToList();
                if (tracks.Count == 0)
                {
                    warnings.Add($"Segment {index + 1} had no usable audio and was skipped.");
                    continue;
                }

                if (manifest.Source == AudioSource.MicAndSystem && tracks.Count < 2)
                {
                    warnings.Add($"Segment {index + 1} was recovered from only one Mic + System channel.");
                }

                var recoveredSegmentPath = File.Exists(segmentPath)
                    ? RebuiltSegmentPath(manifest.Id, index)
                    : segmentPath;
                if (tracks.Count == 1)
                {
                    await Task.Run(
                            () => CopyFileAtomically(tracks[0], recoveredSegmentPath),
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    await Task.Run(
                            () => WaveAudioTools.MixToWave(tracks, recoveredSegmentPath),
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                recoveryArtifacts.Add(recoveredSegmentPath);
                recoveredSegments.Add(recoveredSegmentPath);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var mergedPath = MergedRecoveryPath(manifest.Id);
            recoveryArtifacts.Add(mergedPath);
            if (recoveredSegments.Count > 0)
            {
                await Task.Run(
                        () => WaveAudioTools.ConcatenateToWave(recoveredSegments, mergedPath),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (!TryPrepareWave(mergedPath))
            {
                throw new InvalidOperationException("No usable audio segment was found.");
            }
            else
            {
                warnings.Add("The previously rebuilt session output was used because its source segments were unavailable.");
            }
            cancellationToken.ThrowIfCancellationRequested();

            var duration = WaveAudioTools.ReadDurationSeconds(mergedPath);
            var endedAt = orderedSegments
                .Select(segment => segment.EndedAt ?? segment.StartedAt)
                .DefaultIfEmpty(manifest.UpdatedAt)
                .Max();
            var recoveredAt = timeProvider.GetUtcNow();
            var recording = library.FinishRecording(
                mergedPath,
                manifest.RequestedName,
                manifest.Source,
                manifest.StartedAt,
                endedAt,
                duration,
                recoveredSegments.Count,
                recoveredAt,
                RecoveryNote(manifest.Id, warnings),
                recordingId: manifest.FinalRecordingId);

            manifest.MarkCommitted();
            try
            {
                sessionStore.Save(manifest);
            }
            catch (Exception ex)
            {
                // The final recording already exists. Keep the manifest and all
                // source artifacts so the next run can identify it by the stable
                // recovery marker and finish cleanup without creating a duplicate.
                warnings.Add($"The recording was recovered, but its session could not be marked committed: {ex.Message}");
                return Result(manifest, RecordingRecoveryStatus.Recovered, recording, warnings: warnings);
            }

            CleanupArtifactsAfterCommit(manifest, recoveryArtifacts, warnings);
            return Result(manifest, RecordingRecoveryStatus.Recovered, recording, warnings: warnings);
        }
        catch (OperationCanceledException)
        {
            manifest.RecoveryNote = "Recovery was cancelled; all session artifacts were preserved.";
            TrySaveManifest(manifest, warnings);
            throw;
        }
        catch (Exception ex)
        {
            manifest.RecoveryNote = ex.Message;
            TrySaveManifest(manifest, warnings);
            return Result(
                manifest,
                RecordingRecoveryStatus.Failed,
                errorMessage: ex.Message,
                warnings: warnings);
        }
    }

    private HashSet<string> CollectKnownArtifacts(RecordingSessionManifest manifest)
    {
        var artifacts = new HashSet<string>(pathComparer)
        {
            MergedRecoveryPath(manifest.Id)
        };
        var segments = manifest.AllSegments.ToList();
        for (var index = 0; index < segments.Count; index++)
        {
            var segment = segments[index];
            AddIfExists(artifacts, ResolveArtifactPath(segment.FileName));
            AddIfExists(artifacts, ResolveArtifactPath(segment.MicrophoneFileName));
            AddIfExists(artifacts, ResolveArtifactPath(segment.SystemFileName));
            AddIfExists(artifacts, RebuiltSegmentPath(manifest.Id, index));
            foreach (var path in FindLegacyChannelArtifacts(segment.FileName, RecoveryChannel.Microphone))
            {
                artifacts.Add(path);
            }

            foreach (var path in FindLegacyChannelArtifacts(segment.FileName, RecoveryChannel.System))
            {
                artifacts.Add(path);
            }
        }

        return artifacts;
    }

    private string? FindUsableChannelArtifact(
        string? trackedFileName,
        string segmentFileName,
        RecoveryChannel channel,
        ISet<string> recoveryArtifacts)
    {
        var candidates = new List<string>();
        var trackedPath = ResolveArtifactPath(trackedFileName);
        if (trackedPath is not null && File.Exists(trackedPath))
        {
            candidates.Add(trackedPath);
            recoveryArtifacts.Add(trackedPath);
        }

        foreach (var legacyPath in FindLegacyChannelArtifacts(segmentFileName, channel))
        {
            if (!candidates.Contains(legacyPath, pathComparer))
            {
                candidates.Add(legacyPath);
            }

            recoveryArtifacts.Add(legacyPath);
        }

        return candidates
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault(TryPrepareWave);
    }

    private IReadOnlyList<string> FindLegacyChannelArtifacts(
        string segmentFileName,
        RecoveryChannel channel)
    {
        var safeSegmentName = Path.GetFileName(segmentFileName);
        if (!string.Equals(safeSegmentName, segmentFileName, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(safeSegmentName))
        {
            throw new InvalidDataException("A recording session contains an unsafe segment file name.");
        }

        var baseName = Path.GetFileNameWithoutExtension(safeSegmentName);
        var token = baseName.Split('-', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        var aliases = channel == RecoveryChannel.Microphone
            ? new[] { "mic", "microphone" }
            : new[] { "system" };

        try
        {
            return Directory
                .EnumerateFiles(sessionStore.FolderPath, "*.wav", SearchOption.TopDirectoryOnly)
                .Where(path => IsLegacyTrackName(Path.GetFileName(path), baseName, token, aliases))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .ToList();
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }

    private static bool IsLegacyTrackName(
        string fileName,
        string segmentBaseName,
        string? segmentToken,
        IReadOnlyList<string> aliases)
    {
        var withoutExtension = Path.GetFileNameWithoutExtension(fileName);
        foreach (var alias in aliases)
        {
            if (withoutExtension.StartsWith($".{segmentBaseName}-{alias}-", StringComparison.OrdinalIgnoreCase) ||
                withoutExtension.StartsWith($"{segmentBaseName}-{alias}-", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(segmentToken) &&
                withoutExtension.StartsWith($".segment-{segmentToken}-{alias}", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private RecordingItem? FindPreviouslyRecoveredRecording(RecordingSessionManifest manifest)
    {
        var recordings = library.LoadRecordings();
        if (manifest.FinalRecordingId is { } recordingId && recordingId != Guid.Empty)
        {
            var matchingId = recordings.FirstOrDefault(recording => recording.Id == recordingId);
            if (matchingId is not null)
            {
                return matchingId;
            }
        }

        var marker = RecoveryMarker(manifest.Id);
        return recordings.FirstOrDefault(recording =>
            recording.Metadata.RecoveredAt is not null &&
            recording.Metadata.RecoveryNote?.Contains(marker, StringComparison.OrdinalIgnoreCase) == true);
    }

    private void CommitAndCleanup(RecordingSessionManifest manifest, List<string> warnings)
    {
        manifest.MarkCommitted();
        try
        {
            sessionStore.Save(manifest);
        }
        catch (Exception ex)
        {
            warnings.Add($"The existing recovered recording was found, but its session could not be marked committed: {ex.Message}");
            return;
        }

        CleanupArtifactsAfterCommit(manifest, CollectKnownArtifacts(manifest), warnings);
    }

    private void CleanupCommittedSession(RecordingSessionManifest manifest, List<string> warnings)
    {
        CleanupArtifactsAfterCommit(manifest, CollectKnownArtifacts(manifest), warnings);
    }

    private void CleanupArtifactsAfterCommit(
        RecordingSessionManifest manifest,
        IEnumerable<string> artifacts,
        List<string> warnings)
    {
        var cleanupComplete = true;
        foreach (var path in artifacts.Where(File.Exists).Distinct(pathComparer))
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                cleanupComplete = false;
                warnings.Add($"Could not remove recovery artifact '{Path.GetFileName(path)}': {ex.Message}");
            }
        }

        if (!cleanupComplete)
        {
            return;
        }

        try
        {
            sessionStore.Delete(manifest);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"Could not remove the committed session manifest: {ex.Message}");
        }
    }

    private void TrySaveManifest(RecordingSessionManifest manifest, List<string> warnings)
    {
        try
        {
            sessionStore.Save(manifest);
        }
        catch (Exception saveException)
        {
            warnings.Add($"The recovery error could not be written to the session manifest: {saveException.Message}");
        }
    }

    private bool TryPrepareWave(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        _ = WaveAudioTools.TryRepairWaveHeader(path);
        try
        {
            return WaveAudioTools.ReadDurationSeconds(path) > 0;
        }
        catch
        {
            return false;
        }
    }

    private string? ResolveArtifactPath(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        if (Path.IsPathRooted(fileName) ||
            !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            throw new InvalidDataException("A recording session contains an unsafe artifact path.");
        }

        var rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sessionStore.FolderPath));
        var candidatePath = Path.GetFullPath(Path.Combine(rootPath, fileName));
        var rootWithSeparator = Path.EndsInDirectorySeparator(rootPath)
            ? rootPath
            : $"{rootPath}{Path.DirectorySeparatorChar}";
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!candidatePath.StartsWith(rootWithSeparator, comparison))
        {
            throw new InvalidDataException("A recording session artifact points outside the recordings folder.");
        }

        return candidatePath;
    }

    private string RebuiltSegmentPath(Guid manifestId, int index) =>
        Path.Combine(sessionStore.FolderPath, $".recovery-segment-{manifestId:N}-{index:D4}.wav");

    private string MergedRecoveryPath(Guid manifestId) =>
        Path.Combine(sessionStore.FolderPath, $".recovered-{manifestId:N}.wav");

    private static void CopyFileAtomically(string sourcePath, string destinationPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath) ?? ".");
        var temporaryPath = $"{destinationPath}.copy-{Guid.NewGuid():N}.tmp";
        try
        {
            using (var source = new FileStream(
                       sourcePath,
                       FileMode.Open,
                       FileAccess.Read,
                       FileShare.Read,
                       bufferSize: 81920,
                       FileOptions.SequentialScan))
            using (var destination = new FileStream(
                       temporaryPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 81920,
                       FileOptions.WriteThrough))
            {
                source.CopyTo(destination);
                destination.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, destinationPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
            catch
            {
            }
        }
    }

    private static void AddIfExists(ISet<string> paths, string? path)
    {
        if (path is not null && File.Exists(path))
        {
            paths.Add(path);
        }
    }

    private bool PathsEqual(string firstPath, string secondPath) =>
        pathComparer.Equals(Path.GetFullPath(firstPath), Path.GetFullPath(secondPath));

    private static string RecoveryMarker(Guid sessionId) => $"Session: {sessionId:D}";

    private static string RecoveryNote(Guid sessionId, IReadOnlyCollection<string> warnings)
    {
        var note = $"{RecoveryNotePrefix} {RecoveryMarker(sessionId)}.";
        return warnings.Count == 0
            ? note
            : $"{note} {string.Join(" ", warnings)}";
    }

    private static RecordingRecoveryItemResult Result(
        RecordingSessionManifest manifest,
        RecordingRecoveryStatus status,
        RecordingItem? recording = null,
        string? errorMessage = null,
        IReadOnlyList<string>? warnings = null) =>
        new(
            manifest.Id,
            manifest.RequestedName,
            status,
            recording,
            errorMessage,
            warnings?.ToList() ?? []);

    private enum RecoveryChannel
    {
        Microphone,
        System
    }
}
