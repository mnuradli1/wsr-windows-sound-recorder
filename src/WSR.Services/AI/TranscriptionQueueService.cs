using System.Runtime.ExceptionServices;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using WSR.Core.Models;
using WSR.Core.Storage;

namespace WSR.Services.AI;

public enum TranscriptionQueueStage
{
    Idle,
    Reconciled,
    Refreshed,
    Queued,
    WaitingForCredentials,
    PreparingAudio,
    Transcribing,
    GeneratingTitle,
    Cancelling,
    Cancelled,
    Requeued,
    Removed,
    Completed,
    Failed
}

public sealed class TranscriptionQueueStateChangedEventArgs : EventArgs
{
    public TranscriptionQueueStateChangedEventArgs(
        TranscriptionQueueStage stage,
        string message,
        double progress,
        Guid? jobId,
        TranscriptionQueueSnapshot snapshot)
    {
        Stage = stage;
        Message = message;
        Progress = Math.Clamp(progress, 0, 1);
        JobId = jobId;
        Snapshot = snapshot;
    }

    public TranscriptionQueueStage Stage { get; }
    public string Message { get; }
    public double Progress { get; }
    public Guid? JobId { get; }
    public TranscriptionQueueSnapshot Snapshot { get; }
}

public sealed record TranscriptionQueueSnapshot(
    bool IsProcessing,
    Guid? CurrentJobId,
    IReadOnlyList<TranscriptionJob> Jobs);

public sealed record TranscriptionEnqueueResult(
    bool Enqueued,
    TranscriptionJob Job,
    string? Reason = null);

public sealed class TranscriptionQueueOptions
{
    public bool GenerateAutomaticTitles { get; init; } = true;
    public bool CompressAudioBeforeUpload { get; init; } = true;
    public TimeSpan TitleTimeout { get; init; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// Owns the durable transcription queue for exactly one recording folder.
/// Dispose and recreate the service when the library folder changes.
/// </summary>
public sealed class TranscriptionQueueService : IDisposable, IAsyncDisposable
{
    private readonly object sync = new();
    private readonly RecordingLibrary library;
    private readonly TranscriptionJobStore jobStore;
    private readonly IAIService aiService;
    private readonly ITranscriptionAudioPreparer audioPreparer;
    private readonly Func<AIProvider, bool> isProviderReady;
    private readonly Func<bool> isAutomaticTitleEnabled;
    private readonly Func<bool> isRecordingActive;
    private readonly TranscriptionQueueOptions options;
    private IReadOnlyList<TranscriptionJob> cachedJobs = [];
    private Task? processingTask;
    private CancellationTokenSource? currentCancellation;
    private Guid? currentJobId;
    private long cancellationEpoch;
    private bool isProcessing;
    private bool storeInitialized;
    private bool stopping;
    private bool disposed;

    public TranscriptionQueueService(
        RecordingLibrary library,
        TranscriptionJobStore jobStore,
        IAIService aiService,
        Func<AIProvider, bool>? isProviderReady = null,
        ITranscriptionAudioPreparer? audioPreparer = null,
        TranscriptionQueueOptions? options = null,
        Func<bool>? isAutomaticTitleEnabled = null,
        bool reconcileInterruptedJobsOnConstruction = true,
        Func<bool>? isRecordingActive = null)
    {
        this.library = library ?? throw new ArgumentNullException(nameof(library));
        this.jobStore = jobStore ?? throw new ArgumentNullException(nameof(jobStore));
        this.aiService = aiService ?? throw new ArgumentNullException(nameof(aiService));
        this.isProviderReady = isProviderReady ?? HasEnvironmentCredential;
        this.options = options ?? new TranscriptionQueueOptions();
        this.audioPreparer = audioPreparer ?? new TranscriptionAudioPreparer(
            shouldCompress: () => this.options.CompressAudioBeforeUpload);
        this.isAutomaticTitleEnabled = isAutomaticTitleEnabled
            ?? (() => this.options.GenerateAutomaticTitles);
        this.isRecordingActive = isRecordingActive ?? (() => false);

        if (this.options.TitleTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Title timeout must be positive.");
        }

        if (!PathsEqual(library.FolderPath, jobStore.FolderPath))
        {
            throw new ArgumentException("The recording library and transcription job store must use the same folder.");
        }

        if (reconcileInterruptedJobsOnConstruction)
        {
            ReconcileInterruptedJobs();
        }
    }

    /// <summary>
    /// Events are raised on the queue worker thread. WPF consumers should marshal
    /// updates through their Dispatcher.
    /// </summary>
    public event EventHandler<TranscriptionQueueStateChangedEventArgs>? StateChanged;

    public string FolderPath => library.FolderPath;

    public TranscriptionQueueSnapshot GetSnapshot()
    {
        lock (sync)
        {
            return CachedSnapshotUnsafe();
        }
    }

    public int ReconcileInterruptedJobs()
    {
        List<TranscriptionJob> changedJobs = [];
        lock (sync)
        {
            ThrowIfDisposed();
            foreach (var job in LoadJobsUnsafe())
            {
                var changed = false;
                if (job.Id == Guid.Empty)
                {
                    job.Id = Guid.NewGuid();
                    changed = true;
                }

                if (job.QueuedAt == default)
                {
                    job.QueuedAt = job.StartedAt != default
                        ? job.StartedAt
                        : job.UpdatedAt != default
                            ? job.UpdatedAt
                            : DateTimeOffset.UtcNow;
                    changed = true;
                }

                if (job.Status == TranscriptionJobStatus.Running &&
                    isProcessing &&
                    currentJobId == job.Id)
                {
                    // Refresh/retry can overlap a healthy worker. Only persisted
                    // Running jobs that this service no longer owns are crash
                    // recovery candidates.
                    continue;
                }

                if (job.Status == TranscriptionJobStatus.Running)
                {
                    if (PublishedTranscriptMatchesCheckpoint(job))
                    {
                        job.MarkCompleted(job.TranscriptFileName!);
                    }
                    else
                    {
                        job.RequeueAfterInterruption();
                    }

                    changed = true;
                }

                if (!changed)
                {
                    continue;
                }

                SaveJobUnsafe(job);
                changedJobs.Add(job);
            }
        }

        if (changedJobs.Count > 0)
        {
            RaiseState(
                TranscriptionQueueStage.Reconciled,
                $"Reconciled {changedJobs.Count} interrupted transcription job(s).",
                0,
                changedJobs[0].Id);
        }

        return changedJobs.Count;
    }

    public TranscriptionEnqueueResult Enqueue(
        RecordingItem recording,
        AIProvider provider,
        bool? replacingExistingTranscript = null,
        int previousAttemptCount = 0,
        double? trimStartSeconds = null,
        double? trimEndSeconds = null)
    {
        ArgumentNullException.ThrowIfNull(recording);
        TranscriptionEnqueueResult result;
        lock (sync)
        {
            ThrowIfUnavailable();
            EnsureRecordingBelongsToLibrary(recording);

            var existing = LoadJobsUnsafe().FirstOrDefault(job =>
                job.RecordingID == recording.Id &&
                job.Status is TranscriptionJobStatus.Queued or TranscriptionJobStatus.Running);
            if (existing is not null)
            {
                return new TranscriptionEnqueueResult(
                    false,
                    existing,
                    $"{recording.DisplayName} already has an active transcription job.");
            }

            var job = TranscriptionJob.Queue(
                recording,
                provider,
                replacingExistingTranscript ?? File.Exists(recording.TranscriptPath),
                previousAttemptCount,
                trimStartSeconds,
                trimEndSeconds);
            SaveJobUnsafe(job);
            result = new TranscriptionEnqueueResult(true, job);
        }

        RaiseState(
            TranscriptionQueueStage.Queued,
            $"Queued {recording.DisplayName} for transcription.",
            0,
            result.Job.Id);
        return result;
    }

    public TranscriptionEnqueueResult Retry(Guid jobId)
    {
        TranscriptionJob original;
        RecordingItem recording;
        lock (sync)
        {
            ThrowIfUnavailable();
            original = LoadJobsUnsafe().FirstOrDefault(job => job.Id == jobId)
                ?? throw new InvalidOperationException("The transcription job was not found.");
            if (original.Status is not (TranscriptionJobStatus.Failed or TranscriptionJobStatus.Cancelled))
            {
                throw new InvalidOperationException("Only failed or cancelled jobs can be retried.");
            }

            recording = library.LoadRecordings().FirstOrDefault(item => item.Id == original.RecordingID)
                ?? throw new InvalidOperationException("The recording for this transcription job was not found.");
        }

        return Enqueue(
            recording,
            original.Provider,
            original.ReplacingExistingTranscript,
            original.AttemptCount,
            original.TrimStartSeconds,
            original.TrimEndSeconds);
    }

    /// <summary>
    /// Durably removes every terminal job for a recording and updates the
    /// service-owned snapshot. Active jobs must be cancelled and allowed to
    /// reach a terminal state before their recording can be deleted.
    /// </summary>
    public bool DeleteJobsForRecording(Guid recordingId)
    {
        if (recordingId == Guid.Empty)
        {
            throw new ArgumentException("A recording ID is required.", nameof(recordingId));
        }

        IReadOnlyList<TranscriptionJob> matching;
        lock (sync)
        {
            ThrowIfUnavailable();
            matching = LoadJobsUnsafe()
                .Where(job => job.RecordingID == recordingId)
                .ToList();
            if (matching.Count == 0)
            {
                return false;
            }

            if (matching.Any(job =>
                    job.Status is TranscriptionJobStatus.Queued or TranscriptionJobStatus.Running))
            {
                throw new InvalidOperationException(
                    "Cancel the recording's active transcription job before deleting its queue history.");
            }

            jobStore.Delete(recordingId);
            cachedJobs = cachedJobs
                .Where(job => job.RecordingID != recordingId)
                .ToList();
        }

        RaiseState(
            TranscriptionQueueStage.Removed,
            $"Removed {matching.Count} transcription job(s) for {matching[0].RecordingName}.",
            0,
            null);
        return true;
    }

    /// <summary>
    /// Reloads durable jobs after an external filesystem change. Normal queue
    /// operations keep the cache current and do not require this call.
    /// </summary>
    public TranscriptionQueueSnapshot RefreshFromStore()
    {
        TranscriptionQueueSnapshot snapshot;
        lock (sync)
        {
            ThrowIfUnavailable();
            LoadJobsUnsafe();
            snapshot = CachedSnapshotUnsafe();
        }

        RaiseState(
            TranscriptionQueueStage.Refreshed,
            "Refreshed transcription jobs from storage.",
            0,
            null);
        return snapshot;
    }

    public bool Cancel(Guid jobId)
    {
        TranscriptionJob? changedJob = null;
        var cancellingCurrent = false;
        lock (sync)
        {
            ThrowIfUnavailable();
            var job = LoadJobsUnsafe().FirstOrDefault(item => item.Id == jobId);
            if (job is null || job.Status is not (TranscriptionJobStatus.Queued or TranscriptionJobStatus.Running))
            {
                return false;
            }

            if (job.Status == TranscriptionJobStatus.Running && currentJobId == job.Id)
            {
                // Advance the epoch before signalling cancellation. Every
                // ProcessAsync caller that joined this drain observes the old
                // epoch and must return when the worker unwinds instead of
                // silently starting the next queued job.
                if (currentCancellation is { IsCancellationRequested: false } cancellation)
                {
                    cancellationEpoch++;
                    cancellation.Cancel();
                }

                changedJob = job;
                cancellingCurrent = true;
            }
            else
            {
                job.MarkCancelled();
                SaveJobUnsafe(job);
                changedJob = job;
            }
        }

        RaiseState(
            cancellingCurrent ? TranscriptionQueueStage.Cancelling : TranscriptionQueueStage.Cancelled,
            cancellingCurrent
                ? $"Cancelling {changedJob!.RecordingName}."
                : $"Cancelled {changedJob!.RecordingName}.",
            0,
            changedJob!.Id);
        return true;
    }

    public bool CancelCurrent()
    {
        Guid? jobId;
        lock (sync)
        {
            ThrowIfUnavailable();
            jobId = currentJobId;
        }

        return jobId is not null && Cancel(jobId.Value);
    }

    /// <summary>
    /// Processes every runnable job in FIFO order. Jobs whose provider has no
    /// credential remain queued while later runnable jobs continue.
    /// Cancelling the active job ends the current drain; call this method again
    /// explicitly to process jobs that remain queued.
    /// Cancelling this method only cancels the caller's wait; use Cancel or
    /// ShutdownAsync to cancel the active provider request.
    /// </summary>
    public async Task ProcessAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long requestEpoch;
        lock (sync)
        {
            ThrowIfUnavailable();
            requestEpoch = cancellationEpoch;
        }

        while (true)
        {
            Task cycle;
            lock (sync)
            {
                ThrowIfUnavailable();
                if (processingTask is null || processingTask.IsCompleted)
                {
                    var cycleEpoch = cancellationEpoch;
                    processingTask = Task.Run(() => ProcessCycleAsync(cycleEpoch));
                }

                cycle = processingTask;
            }

            await cycle.WaitAsync(cancellationToken).ConfigureAwait(false);

            lock (sync)
            {
                // Shutdown owns cancellation of the worker. An existing caller
                // awaiting ProcessAsync should finish normally once that worker
                // has requeued its active job.
                if (stopping || disposed)
                {
                    return;
                }

                // A cancellation ends the drain that was already in progress.
                // Only a ProcessAsync call made after that cancellation has the
                // current epoch and is allowed to start a fresh drain.
                if (requestEpoch != cancellationEpoch)
                {
                    return;
                }

                if (!HasRunnableJobUnsafe())
                {
                    return;
                }
            }
        }
    }

    public async Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        Task? task;
        lock (sync)
        {
            if (disposed)
            {
                return;
            }

            stopping = true;
            currentCancellation?.Cancel();
            task = processingTask;
        }

        Exception? processingError = null;
        if (task is not null)
        {
            try
            {
                await task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Some Windows media codecs cannot be interrupted safely. Make
                // every Running job durable as Queued and detach the service so
                // application shutdown is bounded even if that worker is still
                // unwinding in the background.
                CompleteAndPublishShutdown();
                throw;
            }
            catch (Exception exception)
            {
                processingError = exception;
            }
        }

        CompleteAndPublishShutdown();

        if (processingError is not null)
        {
            ExceptionDispatchInfo.Capture(processingError).Throw();
        }
    }

    private void CompleteAndPublishShutdown()
    {
        var requeued = CompleteShutdown();
        if (requeued.Count > 0)
        {
            RaiseState(
                TranscriptionQueueStage.Requeued,
                requeued.Count == 1
                    ? $"Requeued {requeued[0].RecordingName} because the app is shutting down."
                    : $"Requeued {requeued.Count} transcription jobs because the app is shutting down.",
                0,
                requeued[0].Id);
        }
    }

    public void Dispose()
    {
        ShutdownAsync().GetAwaiter().GetResult();
        GC.SuppressFinalize(this);
    }

    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    private async Task ProcessCycleAsync(long cycleEpoch)
    {
        SetProcessing(true);
        TranscriptionJob? waitingJob = null;
        var stoppedAfterCancellation = false;
        try
        {
            while (true)
            {
                TranscriptionJob? job;
                CancellationTokenSource? cancellation;
                lock (sync)
                {
                    if (stopping)
                    {
                        break;
                    }

                    var queued = OrderedQueuedJobsUnsafe();
                    job = queued.FirstOrDefault(item => IsProviderReady(item.Provider));
                    if (job is null)
                    {
                        waitingJob = queued.FirstOrDefault();
                        break;
                    }

                    job.MarkRunning();
                    SaveJobUnsafe(job);
                    currentCancellation?.Dispose();
                    currentCancellation = new CancellationTokenSource();
                    cancellation = currentCancellation;
                    currentJobId = job.Id;
                }

                try
                {
                    await RunJobAsync(job, cancellation.Token).ConfigureAwait(false);
                }
                finally
                {
                    lock (sync)
                    {
                        if (currentJobId == job.Id)
                        {
                            currentJobId = null;
                            currentCancellation?.Dispose();
                            currentCancellation = null;
                        }
                    }
                }

                lock (sync)
                {
                    if (cycleEpoch != cancellationEpoch)
                    {
                        stoppedAfterCancellation = true;
                        break;
                    }
                }
            }
        }
        finally
        {
            SetProcessing(false);
        }

        if (stoppedAfterCancellation)
        {
            // RunJobAsync already published the terminal Cancelled state. Do
            // not immediately overwrite it with a misleading Idle event while
            // runnable jobs intentionally remain paused in the queue.
            return;
        }

        if (waitingJob is not null)
        {
            RaiseState(
                TranscriptionQueueStage.WaitingForCredentials,
                $"Waiting for {waitingJob.Provider.ToDisplayName()} credentials.",
                0,
                waitingJob.Id);
        }
        else
        {
            RaiseState(TranscriptionQueueStage.Idle, "Transcription queue is idle.", 0, null);
        }
    }

    private async Task RunJobAsync(TranscriptionJob job, CancellationToken cancellationToken)
    {
        var transcriptBundlePublished = false;
        try
        {
            var recording = library.LoadRecordings().FirstOrDefault(item => item.Id == job.RecordingID);
            if (recording is null)
            {
                throw new FileNotFoundException("The recording for this transcription job was not found.");
            }

            if (job.RecordingName != recording.DisplayName ||
                job.AudioFileName != Path.GetFileName(recording.AudioPath))
            {
                lock (sync)
                {
                    job.RecordingName = recording.DisplayName;
                    job.AudioFileName = Path.GetFileName(recording.AudioPath);
                    job.UpdatedAt = DateTimeOffset.UtcNow;
                    SaveJobUnsafe(job);
                }
            }

            RaiseState(
                TranscriptionQueueStage.PreparingAudio,
                $"Preparing {recording.DisplayName} for upload.",
                0.2,
                job.Id);
            using var prepared = await audioPreparer
                .PrepareAsync(recording, job, cancellationToken)
                .ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(prepared.CompressionWarning))
            {
                Trace.TraceWarning(
                    "Audio compression fallback for {0}: {1}",
                    recording.DisplayName,
                    prepared.CompressionWarning);
                lock (sync)
                {
                    job.UsedUncompressedAudioFallback = true;
                    job.AudioPreparationWarning = prepared.CompressionWarning;
                    job.UpdatedAt = DateTimeOffset.UtcNow;
                    SaveJobUnsafe(job);
                }
            }
            if (job.Provider == AIProvider.LocalWhisper && isRecordingActive())
            {
                RaiseState(
                    TranscriptionQueueStage.Queued,
                    $"Paused local Whisper for {recording.DisplayName} while recording is active...",
                    0.05,
                    job.Id);
                while (isRecordingActive())
                {
                    await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                }
            }

            RaiseState(
                TranscriptionQueueStage.Transcribing,
                $"Transcribing {recording.DisplayName}.",
                0.25,
                job.Id);
            var transcribeStopwatch = Stopwatch.StartNew();
            var audioDurationSeconds = Math.Max(1.0, recording.DurationSeconds);
            var response = await aiService
                .TranscribeAsync(
                    prepared.FilePath,
                    job.Provider,
                    ratio =>
                    {
                        var clamped = Math.Clamp(ratio, 0, 1);
                        var mappedProgress = 0.25 + clamped * 0.65;
                        var elapsed = transcribeStopwatch.Elapsed.TotalSeconds;
                        var detail = $"{clamped * 100:0}%";
                        if (clamped >= 0.03 && elapsed >= 1.0)
                        {
                            var remainingSec = Math.Max(0, elapsed * (1.0 - clamped) / clamped);
                            var speed = (audioDurationSeconds * clamped) / elapsed;
                            var eta = TimeSpan.FromSeconds(remainingSec);
                            var etaStr = eta.TotalHours >= 1 ? eta.ToString(@"hh\:mm\:ss") : eta.ToString(@"mm\:ss");
                            detail = $"{clamped * 100:0}% · ~{etaStr} left · {speed:0.0}x realtime";
                        }

                        RaiseState(
                            TranscriptionQueueStage.Transcribing,
                            $"Transcribing {recording.DisplayName} ({detail})",
                            mappedProgress,
                            job.Id);
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(response.Text))
            {
                throw new InvalidOperationException(
                    "The provider returned an empty transcript. The existing transcript was not changed.");
            }

            // Cancellation is honored up to the publication boundary. Transcript,
            // segment sidecar, and completed job state then commit as one
            // non-cancellable phase so shutdown cannot leave a Cancelled job with
            // a half-published transcript pair.
            cancellationToken.ThrowIfCancellationRequested();
            lock (sync)
            {
                job.MarkPublishing(
                    Path.GetFileName(recording.TranscriptPath),
                    TranscriptHash(response.Text));
                SaveJobUnsafe(job);
            }

            library.WriteTranscriptBundle(response.Text, response.Segments, recording);
            transcriptBundlePublished = true;

            var completedRecording = recording;
            lock (sync)
            {
                job.RecordingName = recording.DisplayName;
                job.AudioFileName = Path.GetFileName(recording.AudioPath);
                job.MarkCompleted(Path.GetFileName(recording.TranscriptPath));
                SaveJobUnsafe(job);
            }

            if (AutomaticTitleEnabled() &&
                IsDefaultMeetingName(recording.DisplayName) &&
                job.Provider == AIProvider.OpenAI &&
                IsProviderReady(job.Provider) &&
                !string.IsNullOrWhiteSpace(response.Text))
            {
                RaiseState(
                    TranscriptionQueueStage.GeneratingTitle,
                    $"Generating a title for {recording.DisplayName}.",
                    0.9,
                    job.Id);
                try
                {
                    using var titleCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    titleCancellation.CancelAfter(options.TitleTimeout);
                    var title = await aiService
                        .GenerateTitleAsync(response.Text, job.Provider, titleCancellation.Token)
                        .ConfigureAwait(false);
                    var normalizedTitle = NormalizeAutomaticTitle(title);
                    if (!cancellationToken.IsCancellationRequested && !string.IsNullOrWhiteSpace(normalizedTitle))
                    {
                        completedRecording = library.Rename(recording, normalizedTitle);
                        lock (sync)
                        {
                            job.RecordingName = completedRecording.DisplayName;
                            job.AudioFileName = Path.GetFileName(completedRecording.AudioPath);
                            job.TranscriptFileName = Path.GetFileName(completedRecording.TranscriptPath);
                            job.UpdatedAt = DateTimeOffset.UtcNow;
                            SaveJobUnsafe(job);
                        }
                    }
                }
                catch
                {
                    // Auto-title is optional. A usable transcript must not become
                    // failed because naming timed out or the text provider failed.
                }
            }

            RaiseState(
                TranscriptionQueueStage.Completed,
                $"Transcript ready for {completedRecording.DisplayName}.",
                1,
                job.Id);
        }
        catch (OperationCanceledException) when (
            cancellationToken.IsCancellationRequested && !transcriptBundlePublished)
        {
            var requeued = false;
            lock (sync)
            {
                if (stopping)
                {
                    job.RequeueAfterInterruption();
                    requeued = true;
                }
                else
                {
                    job.MarkCancelled();
                }

                SaveJobUnsafe(job);
            }

            RaiseState(
                requeued ? TranscriptionQueueStage.Requeued : TranscriptionQueueStage.Cancelled,
                requeued
                    ? $"Requeued {job.RecordingName} because the app is shutting down."
                    : $"Cancelled {job.RecordingName}.",
                0,
                job.Id);
        }
        catch (Exception exception)
        {
            if (transcriptBundlePublished)
            {
                // The user's transcript is already safely published. Keep the
                // durable Running checkpoint intact so startup can verify it and
                // complete the job without sending the audio to the provider
                // again. The worker still faults so callers can surface the
                // persistence problem instead of reporting a false success.
                throw new IOException(
                    $"The transcript for {job.RecordingName} was published, but its completed queue state could not be saved. WSR will reconcile it without uploading again.",
                    exception);
            }

            Exception? persistenceException = null;
            lock (sync)
            {
                job.MarkFailed(exception.Message);
                try
                {
                    SaveJobUnsafe(job);
                }
                catch (Exception saveException)
                {
                    persistenceException = saveException;
                }
            }

            if (persistenceException is not null)
            {
                throw new AggregateException(
                    $"Transcription failed for {job.RecordingName}, and the failed queue state could not be saved.",
                    exception,
                    persistenceException);
            }

            RaiseState(
                TranscriptionQueueStage.Failed,
                $"Transcription failed for {job.RecordingName}: {exception.Message}",
                0,
                job.Id);
        }
    }

    private IReadOnlyList<TranscriptionJob> CompleteShutdown()
    {
        lock (sync)
        {
            if (disposed)
            {
                return [];
            }

            if (!storeInitialized)
            {
                // A deferred-start service whose folder preflight failed has
                // never owned any durable Running state. Closing it must not
                // touch or create that unavailable folder just to discover an
                // empty cache; a later successful startup performs reconciliation.
                currentCancellation?.Dispose();
                currentCancellation = null;
                currentJobId = null;
                isProcessing = false;
                disposed = true;
                return [];
            }

            // Normally RunJobAsync requeues the active job when cancellation is
            // observed. Reconcile every remaining Running record as a durable
            // backstop if the worker itself faulted during persistence cleanup.
            var requeued = new List<TranscriptionJob>();
            foreach (var active in LoadJobsUnsafe()
                         .Where(job => job.Status == TranscriptionJobStatus.Running))
            {
                if (PublishedTranscriptMatchesCheckpoint(active))
                {
                    active.MarkCompleted(active.TranscriptFileName!);
                    SaveJobUnsafe(active);
                    continue;
                }

                active.RequeueAfterInterruption();
                SaveJobUnsafe(active);
                requeued.Add(active);
            }

            currentCancellation?.Dispose();
            currentCancellation = null;
            currentJobId = null;
            isProcessing = false;
            disposed = true;
            return requeued;
        }
    }

    private void SetProcessing(bool value)
    {
        lock (sync)
        {
            isProcessing = value;
        }
    }

    private IReadOnlyList<TranscriptionJob> OrderedQueuedJobsUnsafe()
    {
        return LoadJobsUnsafe()
            .Where(job => job.Status == TranscriptionJobStatus.Queued)
            .OrderBy(job => job.QueuedAt == default ? job.StartedAt : job.QueuedAt)
            .ThenBy(job => job.Id)
            .ToList();
    }

    private bool HasRunnableJobUnsafe()
    {
        return OrderedQueuedJobsUnsafe().Any(job => IsProviderReady(job.Provider));
    }

    private bool IsProviderReady(AIProvider provider)
    {
        try
        {
            return isProviderReady(provider);
        }
        catch
        {
            return false;
        }
    }

    private bool AutomaticTitleEnabled()
    {
        try
        {
            return isAutomaticTitleEnabled();
        }
        catch
        {
            return false;
        }
    }

    private void EnsureRecordingBelongsToLibrary(RecordingItem recording)
    {
        if (!PathsEqual(recording.FolderPath, library.FolderPath) || !File.Exists(recording.AudioPath))
        {
            throw new InvalidDataException("The recording does not belong to this queue's library or its audio file is missing.");
        }
    }

    private IReadOnlyList<TranscriptionJob> LoadJobsUnsafe()
    {
        var jobs = jobStore.LoadAll();
        storeInitialized = true;
        cachedJobs = jobs.Select(CloneJob).ToList();
        return jobs;
    }

    private void SaveJobUnsafe(TranscriptionJob job)
    {
        jobStore.Save(job);
        cachedJobs = cachedJobs
            .Where(item => item.Id != job.Id)
            .Append(CloneJob(job))
            .OrderByDescending(item => item.UpdatedAt)
            .ToList();
    }

    private TranscriptionQueueSnapshot CachedSnapshotUnsafe()
    {
        return new TranscriptionQueueSnapshot(
            isProcessing,
            currentJobId,
            cachedJobs.Select(CloneJob).ToList());
    }

    private void RaiseState(
        TranscriptionQueueStage stage,
        string message,
        double progress,
        Guid? jobId)
    {
        TranscriptionQueueStateChangedEventArgs args;
        Delegate[] handlers;
        try
        {
            lock (sync)
            {
                // State publication must never touch storage. A read failure here
                // used to escape after a successful Save and could make Enqueue
                // appear failed or rewrite a Completed job as Failed.
                args = new TranscriptionQueueStateChangedEventArgs(
                    stage,
                    message,
                    progress,
                    jobId,
                    CachedSnapshotUnsafe());
                handlers = StateChanged?.GetInvocationList() ?? [];
            }
        }
        catch
        {
            // Observability is best-effort and must not affect durable state.
            return;
        }

        foreach (var callback in handlers)
        {
            try
            {
                ((EventHandler<TranscriptionQueueStateChangedEventArgs>)callback)(this, args);
            }
            catch
            {
                // A presentation callback must not corrupt queue persistence or
                // stop later jobs from running.
            }
        }
    }

    private static TranscriptionJob CloneJob(TranscriptionJob source)
    {
        return new TranscriptionJob
        {
            Id = source.Id,
            RecordingID = source.RecordingID,
            RecordingName = source.RecordingName,
            AudioFileName = source.AudioFileName,
            Provider = source.Provider,
            Status = source.Status,
            AttemptCount = source.AttemptCount,
            StartedAt = source.StartedAt,
            QueuedAt = source.QueuedAt,
            UpdatedAt = source.UpdatedAt,
            CompletedAt = source.CompletedAt,
            TranscriptFileName = source.TranscriptFileName,
            TranscriptContentSha256 = source.TranscriptContentSha256,
            PublicationStartedAt = source.PublicationStartedAt,
            UsedUncompressedAudioFallback = source.UsedUncompressedAudioFallback,
            AudioPreparationWarning = source.AudioPreparationWarning,
            ErrorMessage = source.ErrorMessage,
            ReplacingExistingTranscript = source.ReplacingExistingTranscript,
            TrimStartSeconds = source.TrimStartSeconds,
            TrimEndSeconds = source.TrimEndSeconds
        };
    }

    private void ThrowIfUnavailable()
    {
        ThrowIfDisposed();
        if (stopping)
        {
            throw new ObjectDisposedException(nameof(TranscriptionQueueService), "The queue is shutting down.");
        }
    }

    private bool PublishedTranscriptMatchesCheckpoint(TranscriptionJob job)
    {
        if (string.IsNullOrWhiteSpace(job.TranscriptFileName) ||
            string.IsNullOrWhiteSpace(job.TranscriptContentSha256) ||
            job.PublicationStartedAt is null)
        {
            return false;
        }

        try
        {
            var recording = library.LoadRecordings()
                .FirstOrDefault(item => item.Id == job.RecordingID);
            if (recording is null ||
                !string.Equals(
                    Path.GetFileName(recording.TranscriptPath),
                    job.TranscriptFileName,
                    StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(recording.TranscriptPath))
            {
                return false;
            }

            return string.Equals(
                TranscriptHash(File.ReadAllText(recording.TranscriptPath)),
                job.TranscriptContentSha256,
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (
            exception is IOException or
            UnauthorizedAccessException or
            InvalidDataException or
            NotSupportedException)
        {
            return false;
        }
    }

    private static string TranscriptHash(string transcript) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(transcript)));

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
    }

    private static bool IsDefaultMeetingName(string value)
    {
        return Regex.IsMatch(
            value,
            @"^Meeting \d{4}-\d{2}-\d{2} \d{2}\.\d{2}(?: \(\d+\))?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static string NormalizeAutomaticTitle(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "";
        }

        var unwrapped = value.Trim().Trim('"', '\'', ' ', '.', ',', ':', ';', '\r', '\n', '\t');
        var words = Regex.Split(unwrapped, @"\s+")
            .Where(word => !string.IsNullOrWhiteSpace(word))
            .Take(8);
        return string.Join(" ", words)
            .Trim('"', '\'', ' ', '.', ',', ':', ';');
    }

    private static bool HasEnvironmentCredential(AIProvider provider)
    {
        var variable = provider switch
        {
            AIProvider.ElevenLabs => "ELEVENLABS_API_KEY",
            AIProvider.OpenAI => "OPENAI_API_KEY",
            _ => ""
        };
        return !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable));
    }

    private static bool PathsEqual(string first, string second)
    {
        static string Normalize(string path) => Path.GetFullPath(path)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        return string.Equals(Normalize(first), Normalize(second), StringComparison.OrdinalIgnoreCase);
    }
}
