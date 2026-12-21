using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.Audio;

namespace WSR.Services.Recording;

public enum RecordingSessionCoordinatorState
{
    Idle,
    Starting,
    Capturing,
    Paused,
    Finalizing,
    Failed
}

public sealed record RecordingSessionSnapshot(
    RecordingSessionCoordinatorState State,
    Guid? SessionId,
    AudioSource? Source,
    string? RequestedName,
    DateTimeOffset? StartedAt,
    DateTimeOffset? ActiveSegmentStartedAt,
    RecordingPauseReason? PauseReason,
    TimeSpan ActiveDuration,
    int CompletedSegmentCount,
    bool HasActiveSegment,
    Guid? FinalRecordingId,
    string? RecoveryNote,
    string? ActiveSegmentPath = null)
{
    public bool HasSession => SessionId is not null;
}

public sealed record RecordingStopResult(
    Guid SessionId,
    Guid FinalRecordingId,
    RecordingItem Recording,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    TimeSpan ActiveDuration,
    int SegmentCount,
    IReadOnlyList<string> CleanupWarnings);

public sealed record RecordingSessionPreservationResult(
    Guid? SessionId,
    bool ManifestPreserved,
    string? ManifestPath,
    string? StopFailure,
    RecordingSessionSnapshot PreservedSnapshot);

public sealed class InsufficientRecordingSpaceException(long availableBytes, long requiredBytes)
    : IOException(
        $"The recordings folder has only {availableBytes / (1024 * 1024)} MB free. " +
        $"At least {requiredBytes / (1024 * 1024)} MB is required to start or resume recording.")
{
    public long AvailableBytes { get; } = availableBytes;
    public long RequiredBytes { get; } = requiredBytes;
}

public sealed class RecordingSessionOperationException : Exception
{
    public RecordingSessionOperationException(
        string message,
        Exception innerException,
        RecordingSessionSnapshot snapshot,
        bool recoveryFilesPreserved,
        string? recoveryManifestPath)
        : base(message, innerException)
    {
        Snapshot = snapshot;
        RecoveryFilesPreserved = recoveryFilesPreserved;
        RecoveryManifestPath = recoveryManifestPath;
    }

    public RecordingSessionSnapshot Snapshot { get; }
    public bool RecoveryFilesPreserved { get; }
    public string? RecoveryManifestPath { get; }
}

/// <summary>
/// Owns the durable lifecycle of one recording session. A manifest containing
/// every capture artifact is persisted before an audio device is started, and
/// artifacts are removed only after the final library item has been committed.
/// </summary>
public sealed class RecordingSessionCoordinator : IDisposable
{
    public const long MinimumRecordingFreeSpaceBytes = 256L * 1024 * 1024;
    public const long LowDiskSpaceWarningBytes = 1024L * 1024 * 1024;
    private static readonly TimeSpan DefaultDiskCheckInterval = TimeSpan.FromSeconds(5);

    private readonly IAudioRecorder recorder;
    private readonly RecordingLibrary library;
    private readonly RecordingSessionManifestStore sessionStore;
    private readonly TimeProvider timeProvider;
    private readonly Func<Guid> sessionIdFactory;
    private readonly Func<Guid> finalRecordingIdFactory;
    private readonly Func<DateTimeOffset, string> recordingNameFactory;
    private readonly Func<IReadOnlyList<string>, string, CancellationToken, Task> concatenateAsync;
    private readonly Func<string, long?> availableFreeSpaceProvider;
    private readonly SemaphoreSlim operationGate = new(1, 1);
    private readonly object stateGate = new();

    private RecordingSessionCoordinatorState state = RecordingSessionCoordinatorState.Idle;
    private RecordingSessionManifest? manifest;
    private AudioCaptureOptions captureOptions = new();
    private TimeSpan accumulatedActiveDuration;
    private long? activeClockStartedAt;
    private ITimer? diskCheckTimer;
    private bool lowDiskWarningRaised;
    private int rotationInFlight;
    private int diskCheckInFlight;
    private bool disposed;

    public RecordingSessionCoordinator(
        IAudioRecorder recorder,
        RecordingLibrary library,
        RecordingSessionManifestStore sessionStore,
        TimeProvider? timeProvider = null,
        Func<Guid>? sessionIdFactory = null,
        Func<Guid>? finalRecordingIdFactory = null,
        Func<DateTimeOffset, string>? recordingNameFactory = null,
        Func<IReadOnlyList<string>, string, CancellationToken, Task>? concatenateAsync = null,
        Func<string, long?>? availableFreeSpaceProvider = null)
    {
        this.recorder = recorder ?? throw new ArgumentNullException(nameof(recorder));
        this.library = library ?? throw new ArgumentNullException(nameof(library));
        this.sessionStore = sessionStore ?? throw new ArgumentNullException(nameof(sessionStore));
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.sessionIdFactory = sessionIdFactory ?? Guid.NewGuid;
        this.finalRecordingIdFactory = finalRecordingIdFactory ?? Guid.NewGuid;
        this.recordingNameFactory = recordingNameFactory ?? DefaultRecordingName;
        this.concatenateAsync = concatenateAsync ?? ConcatenateAsync;
        this.availableFreeSpaceProvider = availableFreeSpaceProvider ?? AvailableFreeSpace;

        if (!PathsEqual(library.FolderPath, sessionStore.FolderPath))
        {
            throw new ArgumentException("The recording library and session store must use the same folder.");
        }

        this.recorder.SegmentLimitReached += OnRecorderSegmentLimitReached;
    }

    public event Action<long>? LowDiskSpaceWarning;
    public event Action<RecordingSessionSnapshot, string>? AutoPaused;
    public event Action<RecordingSessionSnapshot>? SegmentRotated;

    public RecordingSessionCoordinatorState State
    {
        get
        {
            lock (stateGate)
            {
                return state;
            }
        }
    }

    public TimeSpan CurrentDuration => Snapshot.ActiveDuration;

    public RecordingSessionSnapshot Snapshot
    {
        get
        {
            lock (stateGate)
            {
                return CreateSnapshotLocked();
            }
        }
    }

    public Task<RecordingSessionSnapshot> StartAsync(
        AudioSource source,
        AudioCaptureOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var requestedName = recordingNameFactory(timeProvider.GetUtcNow());
        return StartAsync(source, requestedName, options, cancellationToken);
    }

    public async Task<RecordingSessionSnapshot> StartAsync(
        AudioSource source,
        string requestedName,
        AudioCaptureOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureState(RecordingSessionCoordinatorState.Idle, "start a recording");
            if (!Enum.IsDefined(source))
            {
                throw new ArgumentOutOfRangeException(nameof(source), source, "The audio source is not supported.");
            }

            ArgumentException.ThrowIfNullOrWhiteSpace(requestedName);
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(library.FolderPath);
            EnsureRecordingSpaceAvailable();

            var now = timeProvider.GetUtcNow();
            var sessionId = sessionIdFactory();
            if (sessionId == Guid.Empty)
            {
                throw new InvalidOperationException("The session ID factory returned an empty ID.");
            }

            if (File.Exists(sessionStore.PathFor(sessionId)))
            {
                throw new InvalidOperationException($"A recording session with ID '{sessionId:D}' already exists.");
            }

            var newManifest = new RecordingSessionManifest
            {
                Id = sessionId,
                Source = source,
                RequestedName = requestedName.Trim(),
                StartedAt = now,
                UpdatedAt = now,
                AccumulatedActiveDuration = 0,
                State = RecordingSessionState.Capturing
            };

            lock (stateGate)
            {
                manifest = newManifest;
                captureOptions = CopyDeviceOptions(options);
                accumulatedActiveDuration = TimeSpan.Zero;
                activeClockStartedAt = null;
                state = RecordingSessionCoordinatorState.Starting;
            }

            try
            {
                return await StartSegmentCaptureAsync(cancellationToken, isInitialStart: true).ConfigureAwait(false);
            }
            catch (RecordingSessionOperationException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // A failure before the first durable manifest means no capture was
                // allowed to start and there are no coordinator-owned artifacts.
                var snapshot = Snapshot;
                ClearRuntimeState();
                throw new RecordingSessionOperationException(
                    "The recording session could not be started.",
                    ex,
                    snapshot,
                    recoveryFilesPreserved: false,
                    recoveryManifestPath: null);
            }
        }
        finally
        {
            operationGate.Release();
        }
    }

    public async Task<RecordingSessionSnapshot> PauseAsync(
        RecordingPauseReason reason = RecordingPauseReason.Manual,
        CancellationToken cancellationToken = default)
    {
        await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The state check deliberately occurs after the gate. A manual resume
            // request from an actionable sleep banner can arrive while suspend
            // finalization is running; it will see Paused instead of being dropped.
            EnsureState(RecordingSessionCoordinatorState.Capturing, "pause the recording");
            StopDiskSpaceMonitor();
            await FinishActiveSegmentAsync(reason).ConfigureAwait(false);
            lock (stateGate)
            {
                state = RecordingSessionCoordinatorState.Paused;
                return CreateSnapshotLocked();
            }
        }
        finally
        {
            operationGate.Release();
        }
    }

    public async Task<RecordingSessionSnapshot> ResumeAsync(CancellationToken cancellationToken = default)
    {
        await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // This decisive check must remain inside the lifecycle gate; see
            // PauseAsync for the suspend/resume overlap case.
            EnsureState(RecordingSessionCoordinatorState.Paused, "resume the recording");
            EnsureRecordingSpaceAvailable();
            lock (stateGate)
            {
                state = RecordingSessionCoordinatorState.Starting;
            }

            return await StartSegmentCaptureAsync(cancellationToken, isInitialStart: false).ConfigureAwait(false);
        }
        finally
        {
            operationGate.Release();
        }
    }

    /// <summary>
    /// Seals the current capture segment and immediately opens a fresh segment
    /// inside the same recording session. Used for automatic ~1 GB WAV segment
    /// rotation and debounced audio-device hot-plug recovery.
    /// </summary>
    public async Task<RecordingSessionSnapshot> RotateSegmentAsync(
        RecordingPauseReason reason = RecordingPauseReason.Manual,
        CancellationToken cancellationToken = default)
    {
        await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureState(RecordingSessionCoordinatorState.Capturing, "rotate the recording segment");
            StopDiskSpaceMonitor();
            await FinishActiveSegmentAsync(reason).ConfigureAwait(false);
            lock (stateGate)
            {
                state = RecordingSessionCoordinatorState.Paused;
            }

            try
            {
                EnsureRecordingSpaceAvailable();
            }
            catch (InsufficientRecordingSpaceException ex)
            {
                var paused = Snapshot;
                AutoPaused?.Invoke(paused, ex.Message);
                return paused;
            }

            lock (stateGate)
            {
                state = RecordingSessionCoordinatorState.Starting;
            }

            var rotated = await StartSegmentCaptureAsync(cancellationToken, isInitialStart: false).ConfigureAwait(false);
            SegmentRotated?.Invoke(rotated);
            return rotated;
        }
        finally
        {
            operationGate.Release();
        }
    }

    /// <summary>
    /// Evaluates available free disk space during an active capture. Emits a
    /// one-time warning under 1 GB and safely seals + pauses the recording under
    /// the 256 MB safety floor.
    /// </summary>
    public async Task CheckDiskSpaceAsync(CancellationToken cancellationToken = default)
    {
        if (State != RecordingSessionCoordinatorState.Capturing)
        {
            return;
        }

        long? availableBytes;
        try
        {
            availableBytes = availableFreeSpaceProvider(library.FolderPath);
        }
        catch
        {
            return;
        }

        if (availableBytes is null or < 0)
        {
            return;
        }

        if (availableBytes.Value < MinimumRecordingFreeSpaceBytes)
        {
            if (State != RecordingSessionCoordinatorState.Capturing)
            {
                return;
            }

            try
            {
                var paused = await PauseAsync(RecordingPauseReason.LowDiskSpace, cancellationToken).ConfigureAwait(false);
                var message = $"Recording paused automatically because the drive has only {availableBytes.Value / (1024 * 1024)} MB free. Free up space before resuming.";
                AutoPaused?.Invoke(paused, message);
            }
            catch (InvalidOperationException)
            {
                // State transitioned concurrently (e.g. user pressed Stop).
            }

            return;
        }

        if (availableBytes.Value < LowDiskSpaceWarningBytes)
        {
            var shouldWarn = false;
            lock (stateGate)
            {
                if (!lowDiskWarningRaised && state == RecordingSessionCoordinatorState.Capturing)
                {
                    lowDiskWarningRaised = true;
                    shouldWarn = true;
                }
            }

            if (shouldWarn)
            {
                LowDiskSpaceWarning?.Invoke(availableBytes.Value);
            }
        }
    }

    public async Task<RecordingStopResult> StopAsync(CancellationToken cancellationToken = default)
    {
        await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var initialState = State;
            if (initialState is not (RecordingSessionCoordinatorState.Capturing or RecordingSessionCoordinatorState.Paused))
            {
                throw new InvalidOperationException($"Cannot stop a recording while the coordinator is {initialState}.");
            }

            lock (stateGate)
            {
                state = RecordingSessionCoordinatorState.Finalizing;
            }

            StopDiskSpaceMonitor();

            try
            {
                // After stop begins, finalization is deliberately non-cancellable:
                // abandoning WAV closure or manifest commits halfway risks data loss.
                if (initialState == RecordingSessionCoordinatorState.Capturing)
                {
                    await FinishActiveSegmentAsync(RecordingPauseReason.Manual).ConfigureAwait(false);
                }

                RecordingSessionManifest current;
                Guid finalRecordingId;
                lock (stateGate)
                {
                    current = RequiredManifestLocked();
                    finalRecordingId = current.FinalRecordingId is { } existing && existing != Guid.Empty
                        ? existing
                        : finalRecordingIdFactory();
                    if (finalRecordingId == Guid.Empty)
                    {
                        throw new InvalidOperationException("The final recording ID factory returned an empty ID.");
                    }

                    current.FinalRecordingId = finalRecordingId;
                    current.MarkFinalizing();
                    current.UpdatedAt = timeProvider.GetUtcNow();
                }

                // This save is the publication boundary: the stable destination ID
                // is durable before any audio or metadata is moved into the library.
                sessionStore.Save(current);

                var segmentPaths = current.CompletedSegments
                    .OrderBy(segment => segment.StartedAt)
                    .Select(segment => ResolveArtifactPath(segment.FileName))
                    .ToList();
                var mergedPath = Path.Combine(library.FolderPath, $".recovered-{current.Id:N}.wav");
                await PrepareFinalAudioAsync(segmentPaths, mergedPath).ConfigureAwait(false);

                var endedAt = current.CompletedSegments
                    .Select(segment => segment.EndedAt ?? segment.StartedAt)
                    .DefaultIfEmpty(current.StartedAt)
                    .Max();
                var duration = TimeSpan.FromSeconds(Math.Max(0, current.AccumulatedActiveDuration));
                var recording = library.FinishRecording(
                    mergedPath,
                    current.RequestedName,
                    current.Source,
                    current.StartedAt,
                    endedAt,
                    duration.TotalSeconds,
                    current.CompletedSegments.Count,
                    recordingId: finalRecordingId);

                lock (stateGate)
                {
                    current.MarkCommitted();
                    current.UpdatedAt = timeProvider.GetUtcNow();
                }

                sessionStore.Save(current);
                var cleanupWarnings = CleanupAfterCommit(current);
                var result = new RecordingStopResult(
                    current.Id,
                    finalRecordingId,
                    recording,
                    current.StartedAt,
                    endedAt,
                    duration,
                    current.CompletedSegments.Count,
                    cleanupWarnings);
                ClearRuntimeState();
                return result;
            }
            catch (RecordingSessionOperationException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw CreatePreservedFailure(
                    "The recording could not be finalized. Its session and available audio were preserved for recovery.",
                    ex);
            }
        }
        finally
        {
            operationGate.Release();
        }
    }

    private Task PrepareFinalAudioAsync(IReadOnlyList<string> segmentPaths, string mergedPath)
    {
        if (segmentPaths.Count != 1)
        {
            return concatenateAsync(segmentPaths, mergedPath, CancellationToken.None);
        }

        // A normal, uninterrupted recording has exactly one segment. Copying that
        // segment before publishing doubles both required free space and stop-time
        // I/O for what can be a multi-gigabyte WAV. Both paths live in the recording
        // folder, so an atomic rename retains the crash-recovery boundary without
        // duplicating the payload. Recovery already treats the well-known merged
        // path as a first-class artifact if publication is interrupted afterwards.
        var sourcePath = Path.GetFullPath(segmentPaths[0]);
        var destinationPath = Path.GetFullPath(mergedPath);
        if (PathsEqual(sourcePath, destinationPath))
        {
            return Task.CompletedTask;
        }

        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException("The completed recording segment was not found.", sourcePath);
        }

        if (File.Exists(destinationPath))
        {
            throw new IOException($"The recording finalization artifact already exists: {destinationPath}");
        }

        File.Move(sourcePath, destinationPath);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Stops capture best-effort, durably retains the session, then detaches it
    /// from this coordinator. This is the non-destructive abort path to use after
    /// a failed operation or when the caller cannot publish the recording now.
    /// </summary>
    public async Task<RecordingSessionPreservationResult> PreserveFailedSessionAsync(
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (State == RecordingSessionCoordinatorState.Idle)
            {
                return new RecordingSessionPreservationResult(
                    null,
                    ManifestPreserved: false,
                    ManifestPath: null,
                    StopFailure: null,
                    PreservedSnapshot: Snapshot);
            }

            var stoppedAt = timeProvider.GetUtcNow();
            StopDiskSpaceMonitor();
            FreezeActiveClock();
            Exception? stopFailure = null;
            if (recorder.IsRecording)
            {
                try
                {
                    await recorder.StopAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    stopFailure = ex;
                }
            }

            RecordingSessionManifest current;
            lock (stateGate)
            {
                current = RequiredManifestLocked();
                if (current.ActiveSegment is not null)
                {
                    current.FinishActiveSegment(
                        stoppedAt,
                        accumulatedActiveDuration.TotalSeconds,
                        current.PauseReason ?? RecordingPauseReason.Manual);
                }

                current.AccumulatedActiveDuration = accumulatedActiveDuration.TotalSeconds;
                current.RecoveryNote = BuildRecoveryNote(note, stopFailure);
                current.UpdatedAt = timeProvider.GetUtcNow();
                state = RecordingSessionCoordinatorState.Failed;
            }

            try
            {
                sessionStore.Save(current);
            }
            catch (Exception saveFailure)
            {
                var combined = stopFailure is null
                    ? saveFailure
                    : new AggregateException(stopFailure, saveFailure);
                throw new RecordingSessionOperationException(
                    "The recording artifacts were retained, but the recovery manifest could not be updated.",
                    combined,
                    Snapshot,
                    RecoveryManifestExists(current),
                    sessionStore.PathFor(current.Id));
            }

            var preservedSnapshot = Snapshot;
            var manifestPath = sessionStore.PathFor(current.Id);
            var result = new RecordingSessionPreservationResult(
                current.Id,
                ManifestPreserved: true,
                ManifestPath: manifestPath,
                StopFailure: stopFailure?.Message,
                PreservedSnapshot: preservedSnapshot);
            ClearRuntimeState();
            return result;
        }
        finally
        {
            operationGate.Release();
        }
    }

    private async Task<RecordingSessionSnapshot> StartSegmentCaptureAsync(
        CancellationToken cancellationToken,
        bool isInitialStart)
    {
        RecordingSessionManifest current;
        string segmentPath;
        string? microphonePath;
        string? systemPath;
        AudioCaptureOptions options;
        RecordingPauseReason? previousPauseReason;
        lock (stateGate)
        {
            current = RequiredManifestLocked();
            previousPauseReason = current.PauseReason;
            var segmentIndex = current.CompletedSegments.Count + 1;
            var prefix = $".segment-{current.Id:N}-{segmentIndex:D4}";
            segmentPath = Path.Combine(library.FolderPath, $"{prefix}.wav");
            microphonePath = current.Source == AudioSource.MicAndSystem
                ? Path.Combine(library.FolderPath, $"{prefix}-microphone.wav")
                : null;
            systemPath = current.Source == AudioSource.MicAndSystem
                ? Path.Combine(library.FolderPath, $"{prefix}-system.wav")
                : null;
            var startedAt = timeProvider.GetUtcNow();
            current.StartActiveSegment(
                Path.GetFileName(segmentPath),
                startedAt,
                microphonePath is null ? null : Path.GetFileName(microphonePath),
                systemPath is null ? null : Path.GetFileName(systemPath));
            current.UpdatedAt = startedAt;
            options = CaptureOptionsForSegment(captureOptions, microphonePath, systemPath);
        }

        var manifestWasDurable = false;
        try
        {
            sessionStore.Save(current);
            manifestWasDurable = true;
            await recorder.StartAsync(current.Source, segmentPath, options, cancellationToken).ConfigureAwait(false);
            RecordingSessionSnapshot startedSnapshot;
            lock (stateGate)
            {
                activeClockStartedAt = timeProvider.GetTimestamp();
                state = RecordingSessionCoordinatorState.Capturing;
                startedSnapshot = CreateSnapshotLocked();
            }

            StartDiskSpaceMonitor();
            return startedSnapshot;
        }
        catch (Exception ex) when (!manifestWasDurable && !isInitialStart)
        {
            // Resume never started capture, so restore the previously durable
            // paused shape before reporting the persistence failure.
            lock (stateGate)
            {
                current.ActiveSegment = null;
                current.PauseReason = previousPauseReason;
                current.UpdatedAt = timeProvider.GetUtcNow();
            }

            throw CreatePreservedFailure(
                "The recording could not be resumed because its next segment could not be persisted.",
                ex);
        }
        catch (Exception ex) when (manifestWasDurable)
        {
            Exception failure = ex;
            try
            {
                await recorder.StopAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception stopFailure)
            {
                failure = new AggregateException(ex, stopFailure);
            }

            // WindowsAudioRecorder removes both Mic + System tracks when either
            // device fails during initial startup. Do not leave an unrecoverable
            // manifest that would fail on every subsequent application launch.
            // Once any tracked artifact exists, however, preservation wins.
            if (isInitialStart && !HasRecoverableArtifacts(current))
            {
                var snapshot = Snapshot;
                try
                {
                    sessionStore.Delete(current);
                    ClearRuntimeState();
                    throw new RecordingSessionOperationException(
                        "Audio capture could not be started and no audio was produced.",
                        failure,
                        snapshot,
                        recoveryFilesPreserved: false,
                        recoveryManifestPath: null);
                }
                catch (RecordingSessionOperationException)
                {
                    throw;
                }
                catch (Exception deleteFailure)
                {
                    failure = new AggregateException(failure, deleteFailure);
                }
            }

            throw CreatePreservedFailure(
                "Audio capture could not be started. The durable session was preserved for recovery.",
                failure);
        }
    }

    private async Task FinishActiveSegmentAsync(RecordingPauseReason reason)
    {
        if (!Enum.IsDefined(reason))
        {
            throw new ArgumentOutOfRangeException(nameof(reason), reason, null);
        }

        var stoppedAt = timeProvider.GetUtcNow();
        FreezeActiveClock();
        Exception? failure = null;
        try
        {
            await recorder.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        RecordingSessionManifest current;
        lock (stateGate)
        {
            current = RequiredManifestLocked();
            current.FinishActiveSegment(stoppedAt, accumulatedActiveDuration.TotalSeconds, reason);
            current.AccumulatedActiveDuration = accumulatedActiveDuration.TotalSeconds;
            current.UpdatedAt = stoppedAt;
        }

        try
        {
            sessionStore.Save(current);
        }
        catch (Exception saveFailure)
        {
            failure = failure is null
                ? saveFailure
                : new AggregateException(failure, saveFailure);
        }

        if (failure is not null)
        {
            throw CreatePreservedFailure(
                "Audio capture did not stop cleanly. The session artifacts were preserved for recovery.",
                failure);
        }
    }

    private void FreezeActiveClock()
    {
        lock (stateGate)
        {
            if (activeClockStartedAt is not { } startedAt)
            {
                return;
            }

            var elapsed = timeProvider.GetElapsedTime(startedAt, timeProvider.GetTimestamp());
            if (elapsed > TimeSpan.Zero)
            {
                accumulatedActiveDuration += elapsed;
            }

            activeClockStartedAt = null;
            if (manifest is not null)
            {
                manifest.AccumulatedActiveDuration = accumulatedActiveDuration.TotalSeconds;
            }
        }
    }

    private RecordingSessionOperationException CreatePreservedFailure(string message, Exception failure)
    {
        RecordingSessionManifest? current;
        lock (stateGate)
        {
            current = manifest;
            state = RecordingSessionCoordinatorState.Failed;
            if (current is not null)
            {
                current.RecoveryNote = failure.Message;
                current.UpdatedAt = timeProvider.GetUtcNow();
            }
        }

        if (current is not null)
        {
            try
            {
                sessionStore.Save(current);
            }
            catch (Exception saveFailure)
            {
                failure = new AggregateException(failure, saveFailure);
            }
        }

        var manifestPath = current is null ? null : sessionStore.PathFor(current.Id);
        return new RecordingSessionOperationException(
            message,
            failure,
            Snapshot,
            current is not null && RecoveryManifestExists(current),
            manifestPath);
    }

    private IReadOnlyList<string> CleanupAfterCommit(RecordingSessionManifest current)
    {
        var warnings = new List<string>();
        var cleanupComplete = true;
        var artifacts = current.AllSegments
            .SelectMany(segment => new[]
            {
                segment.FileName,
                segment.MicrophoneFileName,
                segment.SystemFileName
            })
            .Where(fileName => !string.IsNullOrWhiteSpace(fileName))
            .Select(fileName => ResolveArtifactPath(fileName!))
            .Append(Path.Combine(library.FolderPath, $".recovered-{current.Id:N}.wav"))
            .Distinct(PathComparer())
            .ToList();

        foreach (var path in artifacts.Where(File.Exists))
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                cleanupComplete = false;
                warnings.Add($"Could not remove session artifact '{Path.GetFileName(path)}': {ex.Message}");
            }
        }

        if (cleanupComplete)
        {
            try
            {
                sessionStore.Delete(current);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"Could not remove the committed session manifest: {ex.Message}");
            }
        }

        return warnings;
    }

    private RecordingSessionSnapshot CreateSnapshotLocked()
    {
        var duration = accumulatedActiveDuration;
        if (activeClockStartedAt is { } startedAt)
        {
            var elapsed = timeProvider.GetElapsedTime(startedAt, timeProvider.GetTimestamp());
            if (elapsed > TimeSpan.Zero)
            {
                duration += elapsed;
            }
        }

        var current = manifest;
        return new RecordingSessionSnapshot(
            state,
            current?.Id,
            current?.Source,
            current?.RequestedName,
            current?.StartedAt,
            current?.ActiveSegment?.StartedAt,
            current?.PauseReason,
            duration,
            current?.CompletedSegments.Count ?? 0,
            current?.ActiveSegment is not null,
            current?.FinalRecordingId,
            current?.RecoveryNote,
            current?.ActiveSegment?.FileName is { } activeFileName
                ? Path.Combine(library.FolderPath, activeFileName)
                : null);
    }

    private RecordingSessionManifest RequiredManifestLocked()
    {
        return manifest ?? throw new InvalidOperationException("No recording session is active.");
    }

    private void EnsureState(RecordingSessionCoordinatorState expected, string operation)
    {
        var current = State;
        if (current != expected)
        {
            throw new InvalidOperationException($"Cannot {operation} while the coordinator is {current}.");
        }
    }

    private void ClearRuntimeState()
    {
        StopDiskSpaceMonitor();
        lock (stateGate)
        {
            state = RecordingSessionCoordinatorState.Idle;
            manifest = null;
            captureOptions = new AudioCaptureOptions();
            accumulatedActiveDuration = TimeSpan.Zero;
            activeClockStartedAt = null;
            lowDiskWarningRaised = false;
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        recorder.SegmentLimitReached -= OnRecorderSegmentLimitReached;
        StopDiskSpaceMonitor();
        operationGate.Dispose();
    }

    private void StartDiskSpaceMonitor()
    {
        StopDiskSpaceMonitor();
        if (disposed)
        {
            return;
        }

        try
        {
            diskCheckTimer = timeProvider.CreateTimer(
                static state => ((RecordingSessionCoordinator)state!).OnDiskSpaceTimerTick(),
                this,
                DefaultDiskCheckInterval,
                DefaultDiskCheckInterval);
        }
        catch
        {
            // Custom test TimeProviders without timer support simply skip timer checks.
        }
    }

    private void StopDiskSpaceMonitor()
    {
        var timer = Interlocked.Exchange(ref diskCheckTimer, null);
        timer?.Dispose();
    }

    private void OnDiskSpaceTimerTick()
    {
        if (disposed || State != RecordingSessionCoordinatorState.Capturing)
        {
            return;
        }

        if (Interlocked.Exchange(ref diskCheckInFlight, 1) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await CheckDiskSpaceAsync().ConfigureAwait(false);
            }
            catch
            {
                // Disk-space checks must never throw unobserved exceptions.
            }
            finally
            {
                Interlocked.Exchange(ref diskCheckInFlight, 0);
            }
        });
    }

    private void OnRecorderSegmentLimitReached()
    {
        if (disposed || State != RecordingSessionCoordinatorState.Capturing)
        {
            return;
        }

        if (Interlocked.Exchange(ref rotationInFlight, 1) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await RotateSegmentAsync(RecordingPauseReason.Manual).ConfigureAwait(false);
            }
            catch
            {
                // RotateSegmentAsync preserves the session on disk if reopening fails.
            }
            finally
            {
                Interlocked.Exchange(ref rotationInFlight, 0);
            }
        });
    }

    private bool RecoveryManifestExists(RecordingSessionManifest current)
    {
        return File.Exists(sessionStore.PathFor(current.Id));
    }

    private bool HasRecoverableArtifacts(RecordingSessionManifest current)
    {
        return current.AllSegments.Any(segment =>
            ArtifactExists(segment.FileName) ||
            ArtifactExists(segment.MicrophoneFileName) ||
            ArtifactExists(segment.SystemFileName));
    }

    private bool ArtifactExists(string? fileName)
    {
        return !string.IsNullOrWhiteSpace(fileName) && File.Exists(ResolveArtifactPath(fileName));
    }

    private string ResolveArtifactPath(string fileName)
    {
        if (Path.IsPathRooted(fileName) ||
            string.IsNullOrWhiteSpace(fileName) ||
            !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            throw new InvalidDataException("A recording session contains an unsafe artifact path.");
        }

        var candidate = Path.GetFullPath(Path.Combine(library.FolderPath, fileName));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(library.FolderPath));
        var rootWithSeparator = $"{root}{Path.DirectorySeparatorChar}";
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!candidate.StartsWith(rootWithSeparator, comparison))
        {
            throw new InvalidDataException("A recording session artifact points outside the recordings folder.");
        }

        return candidate;
    }

    private static AudioCaptureOptions CopyDeviceOptions(AudioCaptureOptions? options)
    {
        return new AudioCaptureOptions
        {
            MicrophoneDeviceId = options?.MicrophoneDeviceId,
            SystemDeviceId = options?.SystemDeviceId,
            PreserveDualChannel = options?.PreserveDualChannel == true,
            TargetProcessName = options?.TargetProcessName,
            TargetProcessId = options?.TargetProcessId
        };
    }

    private static AudioCaptureOptions CaptureOptionsForSegment(
        AudioCaptureOptions options,
        string? microphonePath,
        string? systemPath)
    {
        return new AudioCaptureOptions
        {
            MicrophoneDeviceId = options.MicrophoneDeviceId,
            SystemDeviceId = options.SystemDeviceId,
            MicrophoneTrackPath = microphonePath,
            SystemTrackPath = systemPath,
            PreserveDualChannel = options.PreserveDualChannel,
            TargetProcessName = options.TargetProcessName,
            TargetProcessId = options.TargetProcessId
        };
    }

    private static string BuildRecoveryNote(string? note, Exception? stopFailure)
    {
        var requestedNote = string.IsNullOrWhiteSpace(note)
            ? "The session was stopped without publication and preserved for recovery."
            : note.Trim();
        return stopFailure is null
            ? requestedNote
            : $"{requestedNote} Stop error: {stopFailure.Message}";
    }

    private static Task ConcatenateAsync(
        IReadOnlyList<string> inputPaths,
        string outputPath,
        CancellationToken cancellationToken)
    {
        return Task.Run(
            () => WaveAudioTools.ConcatenateToWave(inputPaths, outputPath),
            cancellationToken);
    }

    private static string DefaultRecordingName(DateTimeOffset date) =>
        $"Meeting {date.LocalDateTime:yyyy-MM-dd HH.mm}";

    private void EnsureRecordingSpaceAvailable()
    {
        long? availableBytes;
        try
        {
            availableBytes = availableFreeSpaceProvider(library.FolderPath);
        }
        catch
        {
            // Some network and virtual folders cannot report capacity. Capture is
            // still allowed; device/file errors remain protected by the manifest.
            return;
        }

        if (availableBytes is >= 0 and < MinimumRecordingFreeSpaceBytes)
        {
            throw new InsufficientRecordingSpaceException(
                availableBytes.Value,
                MinimumRecordingFreeSpaceBytes);
        }
    }

    private static long? AvailableFreeSpace(string folderPath)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(folderPath));
            return string.IsNullOrWhiteSpace(root)
                ? null
                : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception exception) when (
            exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool PathsEqual(string first, string second)
    {
        return PathComparer().Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)));
    }

    private static StringComparer PathComparer()
    {
        return OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    }
}
