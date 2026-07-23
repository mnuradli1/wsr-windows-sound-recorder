using System.Collections.ObjectModel;
using System.Threading;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WSR.Core.Models;
using WSR.Services.AI;
using WSR.Windows.Services;

namespace WSR.Windows.ViewModels;

/// <summary>
/// Presentation adapter for <see cref="TranscriptionQueueService"/>.
/// The service remains responsible for persistence and execution; this class
/// owns only bindable queue state and UI-oriented command selection.
/// </summary>
public partial class QueueViewModel : ObservableObject, IDisposable, IAsyncDisposable
{
    private readonly TranscriptionQueueService service;
    private readonly Action<Action> dispatch;
    private readonly int visibleJobLimit;
    private readonly SemaphoreSlim shutdownGate = new(1, 1);
    private IReadOnlyList<TranscriptionJob> allJobs = [];
    private bool shutdownComplete;
    private bool disposed;
    private string? lastServiceMessage;

    [ObservableProperty]
    private TranscriptionJob? selectedJob;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunning))]
    private bool isQueueRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private string queueStatusText = LocalizationService.Current.Get("QueueIdle");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(QueueProgress))]
    private double aiProgress;

    [ObservableProperty]
    private TranscriptionQueueStage lastStage = TranscriptionQueueStage.Idle;

    [ObservableProperty]
    private Guid? currentJobId;

    [ObservableProperty]
    private bool isQueueDetailsOpen;

    public QueueViewModel(
        TranscriptionQueueService service,
        Action<Action>? dispatch = null,
        int visibleJobLimit = 12)
    {
        this.service = service ?? throw new ArgumentNullException(nameof(service));
        this.dispatch = dispatch ?? CreateSynchronizationContextDispatch(SynchronizationContext.Current);
        if (visibleJobLimit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(visibleJobLimit), "The visible job limit must be positive.");
        }

        this.visibleJobLimit = visibleJobLimit;
        TranscriptionJobs = [];

        service.StateChanged += OnQueueStateChanged;
        ApplySnapshot(
            service.GetSnapshot(),
            message: null,
            progress: 0,
            stage: TranscriptionQueueStage.Idle,
            preferredJobId: null);
    }

    public QueueViewModel(
        TranscriptionQueueService service,
        SynchronizationContext synchronizationContext,
        int visibleJobLimit = 12)
        : this(
            service,
            CreateSynchronizationContextDispatch(
                synchronizationContext ?? throw new ArgumentNullException(nameof(synchronizationContext))),
            visibleJobLimit)
    {
    }

    public QueueViewModel(
        TranscriptionQueueService service,
        Dispatcher dispatcher,
        int visibleJobLimit = 12)
        : this(
            service,
            CreateDispatcherDispatch(dispatcher ?? throw new ArgumentNullException(nameof(dispatcher))),
            visibleJobLimit)
    {
    }

    /// <summary>
    /// Raised on the configured presentation dispatcher after the bindable
    /// state has been updated. The shell can use this for cross-domain effects
    /// such as reloading a completed transcript or displaying an error banner.
    /// </summary>
    public event EventHandler<TranscriptionQueueStateChangedEventArgs>? StateApplied;

    /// <summary>
    /// The recent jobs displayed by the existing WPF queue UI.
    /// </summary>
    public ObservableCollection<TranscriptionJob> TranscriptionJobs { get; }

    /// <summary>
    /// Alias useful for smaller queue-specific views.
    /// </summary>
    public ObservableCollection<TranscriptionJob> Jobs => TranscriptionJobs;

    /// <summary>
    /// Full sorted snapshot, including jobs omitted by <see cref="TranscriptionJobs"/>.
    /// </summary>
    public IReadOnlyList<TranscriptionJob> AllJobs => allJobs;

    public string FolderPath => service.FolderPath;
    public bool IsRunning => IsQueueRunning;
    public string StatusText => QueueStatusText;
    public double QueueProgress => AiProgress;
    public bool HasQueueJobs => allJobs.Count > 0;
    public bool HasFailedJobs => allJobs.Any(job => job.Status == TranscriptionJobStatus.Failed);
    public bool HasPendingJobs => allJobs.Any(IsActive);
    public bool HasCancelableJob => allJobs.Any(IsActive);
    public bool ShowQueueBanner => HasPendingJobs || HasFailedJobs;
    public bool HasRetryableJob => allJobs.Any(IsRetryable);

    public bool HasPendingJobForRecording(Guid recordingId)
    {
        return recordingId != Guid.Empty &&
               allJobs.Any(job => job.RecordingID == recordingId && IsActive(job));
    }

    public TranscriptionEnqueueResult Enqueue(
        RecordingItem recording,
        AIProvider provider,
        bool? replacingExistingTranscript = null,
        int previousAttemptCount = 0,
        double? trimStartSeconds = null,
        double? trimEndSeconds = null)
    {
        ThrowIfUnavailable();
        return service.Enqueue(
            recording,
            provider,
            replacingExistingTranscript,
            previousAttemptCount,
            trimStartSeconds,
            trimEndSeconds);
    }

    public async Task<TranscriptionEnqueueResult> EnqueueAndProcessAsync(
        RecordingItem recording,
        AIProvider provider,
        bool? replacingExistingTranscript = null,
        int previousAttemptCount = 0,
        double? trimStartSeconds = null,
        double? trimEndSeconds = null,
        CancellationToken cancellationToken = default)
    {
        var result = Enqueue(
            recording,
            provider,
            replacingExistingTranscript,
            previousAttemptCount,
            trimStartSeconds,
            trimEndSeconds);
        if (result.Enqueued)
        {
            await ProcessAsync(cancellationToken);
        }

        return result;
    }

    public Task ProcessAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfUnavailable();
        return service.ProcessAsync(cancellationToken);
    }

    public bool Cancel(TranscriptionJob? job = null)
    {
        ThrowIfUnavailable();
        var target = job is not null && IsActive(job)
            ? job
            : FindDefaultCancelableJob(service.GetSnapshot());
        return target is not null && service.Cancel(target.Id);
    }

    public bool CancelCurrent()
    {
        ThrowIfUnavailable();
        return service.CancelCurrent();
    }

    public TranscriptionEnqueueResult Retry(TranscriptionJob? job = null)
    {
        ThrowIfUnavailable();
        var target = job is not null && IsRetryable(job)
            ? job
            : service.GetSnapshot().Jobs
                .OrderByDescending(item => item.UpdatedAt)
                .FirstOrDefault(item => item.Status == TranscriptionJobStatus.Failed);
        if (target is null)
        {
            throw new InvalidOperationException(L("NoFailedTranscriptionToRetry"));
        }

        return service.Retry(target.Id);
    }

    public async Task<TranscriptionEnqueueResult> RetryAndProcessAsync(
        TranscriptionJob? job = null,
        CancellationToken cancellationToken = default)
    {
        var result = Retry(job);
        if (result.Enqueued)
        {
            await ProcessAsync(cancellationToken);
        }

        return result;
    }

    public TranscriptionQueueSnapshot RefreshFromStore()
    {
        ThrowIfUnavailable();
        return service.RefreshFromStore();
    }

    public int ReconcileInterruptedJobs()
    {
        ThrowIfUnavailable();
        return service.ReconcileInterruptedJobs();
    }

    public bool DeleteJobsForRecording(Guid recordingId)
    {
        ThrowIfUnavailable();
        return service.DeleteJobsForRecording(recordingId);
    }

    public async Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        await shutdownGate.WaitAsync(cancellationToken);
        try
        {
            if (shutdownComplete)
            {
                return;
            }

            try
            {
                await service.ShutdownAsync(cancellationToken);
            }
            finally
            {
                service.StateChanged -= OnQueueStateChanged;
                shutdownComplete = true;
            }
        }
        finally
        {
            shutdownGate.Release();
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        try
        {
            ShutdownAsync().GetAwaiter().GetResult();
        }
        finally
        {
            disposed = true;
            shutdownGate.Dispose();
            GC.SuppressFinalize(this);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed)
        {
            return;
        }

        try
        {
            await ShutdownAsync();
        }
        finally
        {
            disposed = true;
            shutdownGate.Dispose();
            GC.SuppressFinalize(this);
        }
    }

    [RelayCommand]
    private Task ProcessQueueAsync(CancellationToken cancellationToken)
    {
        return ProcessAsync(cancellationToken);
    }

    [RelayCommand]
    private void CancelJob(TranscriptionJob? job)
    {
        if (!Cancel(job))
        {
            SetLocalStatus(L("TranscriptionJobNoLongerActive"));
        }
    }

    [RelayCommand]
    private async Task RetryJobAsync(TranscriptionJob? job, CancellationToken cancellationToken)
    {
        try
        {
            await RetryAndProcessAsync(job, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // AsyncRelayCommand cancellation is an expected presentation action.
        }
        catch (Exception exception)
        {
            SetLocalStatus(F("QueueOperationFailed", exception.Message));
        }
    }

    [RelayCommand]
    private void RefreshQueue()
    {
        try
        {
            RefreshFromStore();
        }
        catch (Exception exception)
        {
            SetLocalStatus(F("QueueOperationFailed", exception.Message));
        }
    }

    private void OnQueueStateChanged(object? sender, TranscriptionQueueStateChangedEventArgs state)
    {
        try
        {
            dispatch(() =>
            {
                if (disposed)
                {
                    return;
                }

                ApplySnapshot(
                    state.Snapshot,
                    state.Message,
                    state.Progress,
                    state.Stage,
                    state.JobId);
                RaiseStateApplied(state);
            });
        }
        catch
        {
            // The presentation dispatcher may already be shutting down. Queue
            // durability and execution must not depend on a UI callback.
        }
    }

    private void ApplySnapshot(
        TranscriptionQueueSnapshot snapshot,
        string? message,
        double progress,
        TranscriptionQueueStage stage,
        Guid? preferredJobId)
    {
        var previousSelectionId = SelectedJob?.Id;
        allJobs = snapshot.Jobs
            .OrderByDescending(job => job.UpdatedAt)
            .ThenBy(job => job.Id)
            .ToList();

        TranscriptionJobs.Clear();
        foreach (var job in allJobs.Take(visibleJobLimit))
        {
            TranscriptionJobs.Add(job);
        }

        var selectionId = preferredJobId ?? previousSelectionId;
        SelectedJob = selectionId is { } id
            ? allJobs.FirstOrDefault(job => job.Id == id) ?? TranscriptionJobs.FirstOrDefault()
            : TranscriptionJobs.FirstOrDefault();
        CurrentJobId = snapshot.CurrentJobId;
        IsQueueRunning = snapshot.IsProcessing;
        lastServiceMessage = message;
        LastStage = stage;
        QueueStatusText = string.IsNullOrWhiteSpace(message)
            ? DescribeSnapshot(allJobs)
            : LocalizeServiceMessage(stage, preferredJobId, message, allJobs);
        AiProgress = Math.Clamp(progress, 0, 1);

        NotifyDerivedStateChanged();
    }

    private void NotifyDerivedStateChanged()
    {
        OnPropertyChanged(nameof(AllJobs));
        OnPropertyChanged(nameof(HasQueueJobs));
        OnPropertyChanged(nameof(HasFailedJobs));
        OnPropertyChanged(nameof(HasPendingJobs));
        OnPropertyChanged(nameof(HasCancelableJob));
        OnPropertyChanged(nameof(ShowQueueBanner));
        OnPropertyChanged(nameof(HasRetryableJob));
        if (!ShowQueueBanner && IsQueueDetailsOpen)
        {
            IsQueueDetailsOpen = false;
        }
    }

    private void SetLocalStatus(string message)
    {
        QueueStatusText = string.IsNullOrWhiteSpace(message) ? L("QueueIdle") : message;
    }

    private void RaiseStateApplied(TranscriptionQueueStateChangedEventArgs state)
    {
        foreach (var callback in StateApplied?.GetInvocationList() ?? [])
        {
            try
            {
                ((EventHandler<TranscriptionQueueStateChangedEventArgs>)callback)(this, state);
            }
            catch
            {
                // One shell observer must not prevent later presentation hooks.
            }
        }
    }

    private void ThrowIfUnavailable()
    {
        ObjectDisposedException.ThrowIf(disposed || shutdownComplete, this);
    }

    private static TranscriptionJob? FindDefaultCancelableJob(TranscriptionQueueSnapshot snapshot)
    {
        if (snapshot.CurrentJobId is { } currentId)
        {
            var current = snapshot.Jobs.FirstOrDefault(job => job.Id == currentId && IsActive(job));
            if (current is not null)
            {
                return current;
            }
        }

        return snapshot.Jobs.FirstOrDefault(job => job.Status == TranscriptionJobStatus.Running)
            ?? snapshot.Jobs
                .Where(job => job.Status == TranscriptionJobStatus.Queued)
                .OrderBy(job => job.QueuedAt == default ? job.StartedAt : job.QueuedAt)
                .ThenBy(job => job.Id)
                .FirstOrDefault();
    }

    private static string DescribeSnapshot(IReadOnlyList<TranscriptionJob> jobs)
    {
        var displayJob = jobs.FirstOrDefault(job =>
                job.Status is TranscriptionJobStatus.Running or TranscriptionJobStatus.Queued)
            ?? jobs.FirstOrDefault(job => job.Status == TranscriptionJobStatus.Failed)
            ?? jobs.FirstOrDefault();
        return displayJob is null
            ? L("QueueIdle")
            : F("QueueJobStatusFormat", JobStatusText(displayJob.Status), displayJob.RecordingName);
    }

    public void RefreshLocalization()
    {
        QueueStatusText = string.IsNullOrWhiteSpace(lastServiceMessage)
            ? DescribeSnapshot(allJobs)
            : LocalizeServiceMessage(LastStage, CurrentJobId, lastServiceMessage, allJobs);
    }

    private static string LocalizeServiceMessage(
        TranscriptionQueueStage stage,
        Guid? jobId,
        string originalMessage,
        IReadOnlyList<TranscriptionJob> jobs)
    {
        var job = jobId is { } id
            ? jobs.FirstOrDefault(item => item.Id == id)
            : jobs.FirstOrDefault(item => item.Status == TranscriptionJobStatus.Running)
                ?? jobs.FirstOrDefault(item => item.Status == TranscriptionJobStatus.Queued);
        var recordingName = job?.RecordingName ?? L("RecordingGeneric");

        return stage switch
        {
            TranscriptionQueueStage.Idle => L("QueueIdle"),
            TranscriptionQueueStage.Reconciled => L("QueueInterruptedJobsRequeued"),
            TranscriptionQueueStage.Refreshed => L("QueueRefreshed"),
            TranscriptionQueueStage.Queued => F("QueueQueuedRecording", recordingName),
            TranscriptionQueueStage.WaitingForCredentials => F(
                "QueueWaitingForCredentials",
                job?.Provider.ToDisplayName() ?? L("AI")),
            TranscriptionQueueStage.PreparingAudio => F("QueuePreparingAudio", recordingName),
            TranscriptionQueueStage.Transcribing => job?.UsedUncompressedAudioFallback == true
                ? F("QueueTranscribingWavFallback", recordingName)
                : F("QueueTranscribingRecording", recordingName),
            TranscriptionQueueStage.GeneratingTitle => F("QueueGeneratingTitle", recordingName),
            TranscriptionQueueStage.Cancelling => F("QueueCancellingRecording", recordingName),
            TranscriptionQueueStage.Cancelled => F("QueueCancelledRecording", recordingName),
            TranscriptionQueueStage.Requeued => F("QueueRequeuedRecording", recordingName),
            TranscriptionQueueStage.Removed => L("QueueHistoryRemoved"),
            TranscriptionQueueStage.Completed => F("QueueTranscriptReady", recordingName),
            TranscriptionQueueStage.Failed => F(
                "QueueTranscriptionFailed",
                recordingName,
                job?.ErrorMessage ?? originalMessage),
            _ => originalMessage
        };
    }

    private static string JobStatusText(TranscriptionJobStatus status) => L(status switch
    {
        TranscriptionJobStatus.Queued => "JobStatusQueued",
        TranscriptionJobStatus.Running => "JobStatusRunning",
        TranscriptionJobStatus.Completed => "JobStatusCompleted",
        TranscriptionJobStatus.Failed => "JobStatusFailed",
        TranscriptionJobStatus.Cancelled => "JobStatusCancelled",
        _ => "JobStatusUnknown"
    });

    private static string L(string key) => LocalizationService.Current.Get(key);

    private static string F(string key, params object?[] arguments) =>
        LocalizationService.Current.Format(key, arguments);

    private static bool IsActive(TranscriptionJob job)
    {
        return job.Status is TranscriptionJobStatus.Queued or TranscriptionJobStatus.Running;
    }

    private static bool IsRetryable(TranscriptionJob job)
    {
        return job.Status is TranscriptionJobStatus.Failed or TranscriptionJobStatus.Cancelled;
    }

    private static Action<Action> CreateSynchronizationContextDispatch(SynchronizationContext? context)
    {
        return context is null
            ? action => action()
            : action => context.Post(static state => ((Action)state!).Invoke(), action);
    }

    private static Action<Action> CreateDispatcherDispatch(Dispatcher dispatcher)
    {
        return action =>
        {
            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            {
                return;
            }

            _ = dispatcher.BeginInvoke(action, DispatcherPriority.Background);
        };
    }
}
