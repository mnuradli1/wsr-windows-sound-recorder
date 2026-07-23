using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.AI;
using WSR.Services.Audio;
using WSR.Services.Library;
using WSR.Services.Recording;
using WSR.Windows.Services;
using Forms = System.Windows.Forms;

namespace WSR.Windows.ViewModels;

public partial class MainViewModel : ObservableObject, IDisposable
{
    private enum StatusPillState
    {
        Ready,
        Recording,
        Paused,
        Queue,
        Working,
        Saving,
        Unsaved,
        Saved
    }

    private readonly IAudioRecorder recorder;
    private readonly IAIService aiService;
    private readonly DispatcherTimer errorBannerTimer;
    private readonly DispatcherTimer transcriptAutosaveTimer;
    private readonly SemaphoreSlim recordingLifecycleGate = new(1, 1);
    private readonly SemaphoreSlim initializationGate = new(1, 1);
    private readonly CancellationTokenSource lifetimeCancellation = new();
    private CancellationTokenSource? sidecarLoadCancellation;
    private Task sidecarLoadTask = Task.CompletedTask;
    private long sidecarLoadVersion;
    private RecordingItem? transcriptDraftRecording;
    private RecordingLibrary? transcriptDraftLibrary;
    private bool suppressTranscriptChangeTracking;
    private bool isTranscriptDirty;
    private bool isTranscriptSaving;
    private bool isTranscriptLoading;
    private RecordingLibrary library;
    private RecordingSessionManifestStore sessionStore;
    private RecordingRecoveryService recoveryService;
    private TranscriptionJobStore jobStore;
    private bool shuttingDown;
    private bool disposed;
    private int handlingCaptureFault;
    private TaskCompletionSource? busyCompletion;
    private Exception? configuredFolderInitializationError;
    private bool queueStorageInitialized;
    private bool isExportPreviewInvalidated = true;
    private string exportPreviewTextCache = "";

    [ObservableProperty]
    private ObservableCollection<TranscriptSegment> transcriptSegments = [];

    [ObservableProperty]
    private TranscriptExportFormat selectedExportFormat = TranscriptExportFormat.Markdown;

    [ObservableProperty]
    private string statusMessage = LocalizationService.Current.Get("StatusReady");

    [ObservableProperty]
    private bool isBusy;

    [ObservableProperty]
    private string transcriptText = "";

    [ObservableProperty]
    private string summaryText = "";

    [ObservableProperty]
    private string renameDraft = "";

    [ObservableProperty]
    private string lastExportPath = "";

    [ObservableProperty]
    private string errorBannerText = "";

    [ObservableProperty]
    private int pendingRecoveryCount;

    [ObservableProperty]
    private bool showSleepResumePrompt;

    [ObservableProperty]
    private bool isLibraryAvailable;

    [ObservableProperty]
    private bool isLibraryInitializing;

    [ObservableProperty]
    private string libraryUnavailableMessage = "";

    public MainViewModel(IAudioRecorder recorder, IAIService aiService)
        : this(recorder, aiService, new WindowsAudioDeviceCatalog(), new AppSettingsStore(), new WindowsCredentialStore())
    {
    }

    public MainViewModel(
        IAudioRecorder recorder,
        IAIService aiService,
        IAudioDeviceCatalog deviceCatalog,
        IAppSettingsStore settingsStore,
        IApiCredentialStore credentialStore)
    {
        this.recorder = recorder;
        this.aiService = aiService;
        Settings = new SettingsViewModel(
            settingsStore,
            credentialStore,
            new ProcessApiKeyEnvironment(),
            new WindowsSettingsAppearanceService(),
            deviceCatalog,
            deferAudioDeviceLoad: true);
        Settings.PropertyChanged += OnSettingsPropertyChanged;
        Settings.RecordingsFolderChangeRequested += OnRecordingsFolderChangeRequested;
        StatusMessage = L("StatusReady");
        var folder = ResolveConfiguredFolder(Settings.RecordingsFolderPath);
        library = new RecordingLibrary(folder);
        Library = CreateLibraryViewModel(
            new RecordingLibraryWorkspace(library, loadImmediately: false),
            watchFileSystem: false);
        Library.SelectedSort = Settings.RecordingSort;
        sessionStore = new RecordingSessionManifestStore(folder);
        Recording = CreateRecordingViewModel(library, sessionStore);
        Recording.PropertyChanged += OnRecordingStateChanged;
        recoveryService = new RecordingRecoveryService(library, sessionStore);
        jobStore = new TranscriptionJobStore(folder);
        Queue = CreateQueueViewModel(CreateQueueService(reconcileInterruptedJobs: false));
        Playback = new PlaybackViewModel(Settings.PlaybackSpeed);
        Playback.PropertyChanged += OnPlaybackPropertyChanged;
        Playback.NotificationRaised += OnPlaybackNotificationRaised;
        Playback.PlaybackSpeedPreferenceChanged += OnPlaybackSpeedPreferenceChanged;
        transcriptAutosaveTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(750)
        };
        transcriptAutosaveTimer.Tick += OnTranscriptAutosaveTick;
        TranscriptSegments.CollectionChanged += OnTranscriptSegmentsCollectionChanged;
        ApplyLibrarySelection(Library.SelectedRecording);

        ExportFormats = Enum.GetValues<TranscriptExportFormat>();

        CleanupStaleTranscriptionFiles();

        recorder.CaptureFaulted += OnCaptureFaulted;
        errorBannerTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        errorBannerTimer.Tick += (_, _) =>
        {
            errorBannerTimer.Stop();
            ErrorBannerText = "";
        };
    }

    public IReadOnlyList<TranscriptExportFormat> ExportFormats { get; }
    public IReadOnlyList<double> PlaybackSpeeds => Playback.PlaybackSpeeds;
    public SettingsViewModel Settings { get; }
    public LibraryViewModel Library { get; private set; }
    public RecordingSessionViewModel Recording { get; private set; }
    public QueueViewModel Queue { get; private set; }
    public PlaybackViewModel Playback { get; }

    /// <summary>
    /// Loads the existing library after the window has started rendering. The
    /// workspace intentionally skips synchronous disk I/O in the constructor,
    /// so startup must perform this first asynchronous refresh explicitly.
    /// </summary>
    public async Task InitializeAsync()
    {
        await initializationGate.WaitAsync(lifetimeCancellation.Token);
        try
        {
            if (disposed || shuttingDown)
            {
                return;
            }

            IsLibraryInitializing = true;
            LibraryUnavailableMessage = "";
            var deviceInitialization = Settings.InitializeAudioDevicesAsync(
                lifetimeCancellation.Token);
            var pathError = configuredFolderInitializationError;
            if (pathError is not null)
            {
                await deviceInitialization;
                throw new IOException(
                    $"The configured recordings folder path is invalid: {Settings.RecordingsFolderPath}",
                    pathError);
            }

            var storageValidation = ValidateRecordingFolderAsync(
                library.FolderPath,
                lifetimeCancellation.Token);
            await Task.WhenAll(deviceInitialization, storageValidation);
            if (!queueStorageInitialized)
            {
                await Task.Run(
                    () => Queue.ReconcileInterruptedJobs(),
                    lifetimeCancellation.Token);
                queueStorageInitialized = true;
            }
            else
            {
                await Task.Run(
                    () => Queue.RefreshFromStore(),
                    lifetimeCancellation.Token);
            }
            await Library.RefreshAsync(lifetimeCancellation.Token);
            Library.StartWatching();
            await RefreshPendingRecoveryCountAsync(lifetimeCancellation.Token);
            SetLibraryAvailable();

            if (Queue.AllJobs.Any(job => job.Status == TranscriptionJobStatus.Queued))
            {
                ObserveBackgroundTask(
                    Queue.ProcessAsync(),
                    L("TranscriptionQueueOperation"),
                    markLibraryUnavailableOnStorageFailure: true);
            }
        }
        catch (OperationCanceledException) when (lifetimeCancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            SetLibraryUnavailable(exception);
        }
        finally
        {
            IsLibraryInitializing = false;
            initializationGate.Release();
            RefreshDerivedState();
        }
    }

    public RecordingItem? SelectedRecording
    {
        get => Library.SelectedRecording;
        set => Library.SelectedRecording = value;
    }
    public bool IsRecording => Recording.IsRecording;
    public bool IsRecordingPaused => Recording.IsPaused;
    public ObservableCollection<TranscriptionJob> TranscriptionJobs => Queue.TranscriptionJobs;
    public TranscriptionJob? SelectedJob
    {
        get => Queue.SelectedJob;
        set => Queue.SelectedJob = value;
    }
    public string QueueStatusText => Queue.QueueStatusText;
    public double AiProgress => Queue.AiProgress;
    public bool IsQueueRunning => Queue.IsQueueRunning;
    public ObservableCollection<double> WaveformPeaks => Playback.WaveformPeaks;
    public bool IsPlaying => Playback.IsPlaying;
    public double PlaybackSpeed
    {
        get => Playback.PlaybackSpeed;
        set => Playback.PlaybackSpeed = value;
    }
    public double PlaybackPositionSeconds
    {
        get => Playback.PlaybackPositionSeconds;
        set => Playback.PlaybackPositionSeconds = value;
    }
    public double TrimStartSeconds
    {
        get => Playback.TrimStartSeconds;
        set => Playback.TrimStartSeconds = value;
    }
    public double TrimEndSeconds
    {
        get => Playback.TrimEndSeconds;
        set => Playback.TrimEndSeconds = value;
    }
    public string FolderPath => library.FolderPath;
    public string RecordingButtonText => L(IsRecording ? "ActionStop" : "ActionRecord");
    public string PauseButtonText => L(IsRecordingPaused ? "ActionResume" : "ActionPause");
    public System.Windows.Media.Brush RecordingButtonBrush => IsRecording
        ? ThemeBrush("RedPressedBrush")
        : ThemeBrush("RedBrush");
    private StatusPillState CurrentStatusPillState => IsRecordingPaused
        ? StatusPillState.Paused
        : IsRecording
            ? StatusPillState.Recording
            : IsQueueRunning
                ? StatusPillState.Queue
                : IsBusy
                    ? StatusPillState.Working
                    : IsTranscriptSaving
                        ? StatusPillState.Saving
                        : IsTranscriptDirty
                            ? StatusPillState.Unsaved
                            : SelectedRecording is null
                                ? StatusPillState.Ready
                                : StatusPillState.Saved;
    public string StatusPillText => L(CurrentStatusPillState switch
    {
        StatusPillState.Recording => "StatusRecording",
        StatusPillState.Paused => "StatusPaused",
        StatusPillState.Queue => "StatusAIQueue",
        StatusPillState.Working => "StatusWorking",
        StatusPillState.Saving => "StatusSaving",
        StatusPillState.Unsaved => "StatusUnsaved",
        StatusPillState.Saved => "StatusSaved",
        _ => "StatusReady"
    });
    public System.Windows.Media.Brush StatusPillBackgroundBrush => CurrentStatusPillState switch
    {
        StatusPillState.Recording => ThemeBrush("RedSoftBrush"),
        StatusPillState.Paused => ThemeBrush("WarningSoftBrush"),
        StatusPillState.Queue => ThemeBrush("AccentSoftBrush"),
        StatusPillState.Working => ThemeBrush("AccentSoftBrush"),
        StatusPillState.Saving => ThemeBrush("AccentSoftBrush"),
        StatusPillState.Unsaved => ThemeBrush("WarningSoftBrush"),
        StatusPillState.Saved => ThemeBrush("SuccessSoftBrush"),
        _ => ThemeBrush("PanelSurfaceBrush")
    };
    public System.Windows.Media.Brush StatusPillBorderBrush => CurrentStatusPillState switch
    {
        StatusPillState.Recording => ThemeBrush("RedBorderBrush"),
        StatusPillState.Paused => ThemeBrush("WarningBorderBrush"),
        StatusPillState.Queue => ThemeBrush("AccentBorderBrush"),
        StatusPillState.Working => ThemeBrush("AccentBorderBrush"),
        StatusPillState.Saving => ThemeBrush("AccentBorderBrush"),
        StatusPillState.Unsaved => ThemeBrush("WarningBorderBrush"),
        StatusPillState.Saved => ThemeBrush("SuccessBorderBrush"),
        _ => ThemeBrush("BorderBrushMuted")
    };
    public System.Windows.Media.Brush StatusPillForegroundBrush => CurrentStatusPillState switch
    {
        StatusPillState.Recording => ThemeBrush("RedTextBrush"),
        StatusPillState.Paused => ThemeBrush("WarningTextBrush"),
        StatusPillState.Queue => ThemeBrush("AccentTextBrush"),
        StatusPillState.Working => ThemeBrush("AccentTextBrush"),
        StatusPillState.Saving => ThemeBrush("AccentTextBrush"),
        StatusPillState.Unsaved => ThemeBrush("WarningTextBrush"),
        StatusPillState.Saved => ThemeBrush("SuccessTextBrush"),
        _ => ThemeBrush("TextSecondaryBrush")
    };
    public string SelectedRecordingTitle => Playback.SelectedRecordingTitle;
    public string SelectedRecordingPath => Playback.SelectedRecordingPath;
    public string SelectedRecordingMeta => Playback.SelectedRecordingMeta;
    public string SourceHintText => IsRecording
        ? IsRecordingPaused
            ? F("PausedSourceFormat", LocalizedDisplayNames.AudioSource(Settings.SelectedSource))
            : F("RecordingSourceFormat", LocalizedDisplayNames.AudioSource(Settings.SelectedSource))
        : F("NextRecordingSourceFormat", LocalizedDisplayNames.AudioSource(Settings.SelectedSource));
    public string RecordingCountText => F(
        Library.Recordings.Count == 1 ? "RecordingCountOne" : "RecordingCountMany",
        Library.Recordings.Count);
    public string PlayButtonText => Playback.PlayButtonText;
    public string TranscribeButtonText => L(HasPendingJobForSelectedRecording
        ? "StatusQueued"
        : SelectedRecording is not null && !HasApiKeyForSelectedProvider
            ? "ActionAddAIKey"
            : "ActionTranscribe");
    public string ApiKeyStatus => F(
        HasApiKeyForSelectedProvider ? "ProviderKeyReady" : "ProviderKeyMissing",
        Settings.SelectedProvider.ToDisplayName());
    public string AiSettingsTitle => F("ProviderKeyTitle", Settings.SelectedProvider.ToDisplayName());
    public string AiSettingsHelpText => HasApiKeyForSelectedProvider
        ? L("TranscriptionReadyHelp")
        : F("AddProviderKeyHelp", Settings.SelectedProvider.ToDisplayName());
    public string FolderReadinessText => L(Directory.Exists(library.FolderPath) ? "FolderReady" : "FolderWillBeCreated");
    public string AiReadinessText => L(HasApiKeyForSelectedProvider ? "AIReady" : "AIKeyMissing");
    public System.Windows.Media.Brush AiReadinessBackgroundBrush => HasApiKeyForSelectedProvider
        ? ThemeBrush("SuccessSoftBrush")
        : ThemeBrush("WarningSoftBrush");
    public System.Windows.Media.Brush AiReadinessBorderBrush => HasApiKeyForSelectedProvider
        ? ThemeBrush("SuccessBorderBrush")
        : ThemeBrush("WarningBorderBrush");
    public System.Windows.Media.Brush AiReadinessForegroundBrush => HasApiKeyForSelectedProvider
        ? ThemeBrush("SuccessTextBrush")
        : ThemeBrush("WarningTextBrush");
    public string PrivacyBoundaryText => L("LocalUntilTranscribe");
    public string SelectedRecordingStatusText => L(SelectedRecording is null ? "NoRecordingSelected" : "AudioSavedLocally");
    public string SelectedRecordingActionHint => SelectedRecording is null
        ? L("SelectOrRecordActionHint")
        : HasApiKeyForSelectedProvider
            ? L("ReviewBeforeUploadHint")
            : L("ReviewAddKeyHint");
    public string TranscribeHelpText => SelectedRecording is null
        ? L("SelectBeforeTranscribing")
        : IsBusy
            ? L("WaitForCurrentTask")
            : !HasApiKeyForSelectedProvider
                ? F("OpenSettingsAddProviderKey", Settings.SelectedProvider.ToDisplayName())
                : HasActiveTrim
                    ? F("UploadsOnlyRange", Playback.TrimRangeValueText)
                    : L("UploadsSelectedWhenClicked");
    public string UploadEstimateText
    {
        get
        {
            if (SelectedRecording is null)
            {
                return "";
            }

            var estimate = AudioUploadEstimator.Estimate(
                SelectedRecording,
                Playback.CurrentTrimRange,
                Settings.CompressAudioBeforeUpload);
            return F(
                estimate.IsCompressed ? "EstimatedUploadCompressed" : "EstimatedUploadOriginal",
                FormatByteSize(estimate.EstimatedBytes),
                FormatDuration(estimate.SelectedDuration));
        }
    }
    public string ExportDestinationText => SelectedRecording is null
        ? L("ExportsSavedNextToSelection")
        : F("ExportsSaveNextToFile", SelectedRecording.DisplayName);
    public bool HasLastExport => !string.IsNullOrWhiteSpace(LastExportPath) && File.Exists(LastExportPath);
    public bool CanOpenLastExport => HasLastExport;
    public string LastExportFileText => HasLastExport
        ? F("LastExportFile", Path.GetFileName(LastExportPath))
        : L("NoExportForSelection");
    public string DeviceStatusText => Settings.SelectedSource is AudioSource.Microphone or AudioSource.MicAndSystem && !Settings.MicrophoneReadiness.CanRecord
        ? LocalizedDisplayNames.AudioDeviceReadiness(Settings.MicrophoneReadiness.Message)
        : Settings.SystemDevices.Count <= 1 && Settings.SelectedSource != AudioSource.Microphone
            ? L("NoActiveSystemOutput")
            : L("DevicesReady");
    public string PlaybackPositionText => Playback.PlaybackPositionText;
    public string TrimRangeText => Playback.TrimRangeText;
    public double SelectedRecordingDurationSeconds => Playback.SelectedRecordingDurationSeconds;
    public bool HasApiKeyForSelectedProvider => Settings.HasApiKeyForSelectedProvider;
    public bool HasRecordings => Library.HasRecordings;
    public bool HasSelectedRecording => SelectedRecording is not null;
    public bool HasTranscriptText => !string.IsNullOrWhiteSpace(TranscriptText);
    public bool HasSummaryText => !string.IsNullOrWhiteSpace(SummaryText);
    public bool HasTranscriptSegments => TranscriptSegments.Count > 0;
    public bool IsTranscriptDirty => isTranscriptDirty;
    public bool IsTranscriptSaving => isTranscriptSaving;
    public bool IsTranscriptLoading => isTranscriptLoading;
    public string TranscriptSaveStatusText => SelectedRecording is null
        ? ""
        : L(IsTranscriptSaving
            ? "TranscriptSaving"
            : IsTranscriptDirty
                ? "TranscriptUnsaved"
                : "TranscriptSaved");
    public bool HasQueueJobs => Queue.HasQueueJobs;
    public bool HasFailedJobs => Queue.HasFailedJobs;
    public bool HasPendingJobs => Queue.HasPendingJobs;
    public bool HasPendingRecoveries => PendingRecoveryCount > 0;
    public string RecoveryStatusText => PendingRecoveryCount == 1
        ? F("RecoverInterruptedRecordingOne", PendingRecoveryCount)
        : F("RecoverInterruptedRecordingMany", PendingRecoveryCount);
    public bool HasCancelableJob => Queue.HasCancelableJob;
    public bool ShowQueueBanner => HasPendingJobs || HasFailedJobs;
    public bool HasErrorBanner => !string.IsNullOrWhiteSpace(ErrorBannerText);
    public bool HasLibraryFilter => Library.HasLibraryFilter;
    public string ExportPreviewText
    {
        get
        {
            if (!isExportPreviewInvalidated)
            {
                return exportPreviewTextCache;
            }

            exportPreviewTextCache = SelectedRecording is null || !HasContentForSelectedExportFormat
                ? ""
                : TranscriptExporter.PreviewText(
                    SelectedRecording,
                    TranscriptText,
                    TranscriptSegments,
                    SelectedExportFormat,
                    CurrentTranscriptExportLabels(SelectedRecording.Source));
            isExportPreviewInvalidated = false;
            return exportPreviewTextCache;
        }
    }
    public bool HasExportPreview => !string.IsNullOrWhiteSpace(ExportPreviewText);
    public bool HasActiveTrim => Playback.HasActiveTrim;
    public bool HasLibraryUnavailableError =>
        !IsLibraryAvailable && !string.IsNullOrWhiteSpace(LibraryUnavailableMessage);
    public bool CanRetryLibrary => HasLibraryUnavailableError && !IsLibraryInitializing && !shuttingDown;
    public bool CanSelectRecordings => IsLibraryAvailable && !IsRecording && !IsBusy;
    public bool HasPendingJobForSelectedRecording =>
        SelectedRecording is not null && Queue.HasPendingJobForRecording(SelectedRecording.Id);
    public bool CanUseSelectedRecordingActions =>
        IsLibraryAvailable && HasSelectedRecording && !IsRecording && !IsBusy;
    public bool CanMutateSelectedRecording => CanUseSelectedRecordingActions && !HasPendingJobForSelectedRecording;
    public bool CanChangeLibraryFolder =>
        !IsRecording && !IsBusy && !IsLibraryInitializing && !HasPendingJobs;
    public bool CanPauseRecording => IsRecording;
    public bool CanRename => CanMutateSelectedRecording && !string.IsNullOrWhiteSpace(RenameDraft);
    public bool CanPlaySelected => Playback.CanPlaySelected;
    public bool CanTranscribe => CanUseSelectedRecordingActions && !HasPendingJobForSelectedRecording;
    public bool CanSummarize => CanMutateSelectedRecording && !string.IsNullOrWhiteSpace(TranscriptText) && Settings.HasApiKey(AIProvider.OpenAI);
    public bool CanCopyTranscript => !string.IsNullOrWhiteSpace(TranscriptText);
    public bool CanCopySummary => !string.IsNullOrWhiteSpace(SummaryText);
    public bool CanCopyTranscriptAndSummary => CanCopyTranscript || CanCopySummary;
    public bool CanExportTranscript => CanUseSelectedRecordingActions && HasContentForSelectedExportFormat;
    public bool CanSaveTranscript => CanMutateSelectedRecording && IsTranscriptDirty && !IsTranscriptLoading;
    private bool HasContentForSelectedExportFormat => SelectedExportFormat == TranscriptExportFormat.Srt
        ? TranscriptSegments.Any(segment => !string.IsNullOrWhiteSpace(segment.Text))
        : !string.IsNullOrWhiteSpace(TranscriptText);
    partial void OnTranscriptSegmentsChanged(
        ObservableCollection<TranscriptSegment>? oldValue,
        ObservableCollection<TranscriptSegment> newValue)
    {
        if (oldValue is not null)
        {
            oldValue.CollectionChanged -= OnTranscriptSegmentsCollectionChanged;
        }
        newValue.CollectionChanged += OnTranscriptSegmentsCollectionChanged;
        RefreshTranscriptSegmentDependentState();
    }

    private void OnTranscriptSegmentsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RefreshTranscriptSegmentDependentState();
    }

    private void RefreshTranscriptSegmentDependentState()
    {
        OnPropertyChanged(nameof(HasTranscriptSegments));
        OnPropertyChanged(nameof(CanExportTranscript));
        InvalidateExportPreview();
    }

    partial void OnSelectedExportFormatChanged(TranscriptExportFormat value)
    {
        OnPropertyChanged(nameof(CanExportTranscript));
        InvalidateExportPreview();
    }

    partial void OnIsBusyChanged(bool value)
    {
        if (value)
        {
            busyCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        else
        {
            busyCompletion?.TrySetResult();
            busyCompletion = null;
        }

        RefreshDerivedState();
    }

    partial void OnTranscriptTextChanged(string value)
    {
        RefreshTranscriptDependentState();
        if (suppressTranscriptChangeTracking || shuttingDown || disposed)
        {
            return;
        }

        var recording = transcriptDraftRecording;
        if (recording is null || SelectedRecording?.Id != recording.Id)
        {
            return;
        }

        if (IsTranscriptLoading)
        {
            // A keystroke is authoritative. Prevent the asynchronous sidecar read
            // that was started for this selection from overwriting the user's edit.
            Interlocked.Increment(ref sidecarLoadVersion);
            sidecarLoadCancellation?.Cancel();
            SetTranscriptLoading(false);
        }

        SetTranscriptSaveState(dirty: true, saving: false);
        transcriptAutosaveTimer.Stop();
        transcriptAutosaveTimer.Start();
    }
    partial void OnSummaryTextChanged(string value) => RefreshSummaryDependentState();

    private void RefreshTranscriptDependentState()
    {
        OnPropertyChanged(nameof(HasTranscriptText));
        OnPropertyChanged(nameof(CanSummarize));
        OnPropertyChanged(nameof(CanCopyTranscript));
        OnPropertyChanged(nameof(CanCopyTranscriptAndSummary));
        OnPropertyChanged(nameof(CanExportTranscript));
        InvalidateExportPreview();
    }

    private void RefreshSummaryDependentState()
    {
        OnPropertyChanged(nameof(HasSummaryText));
        OnPropertyChanged(nameof(CanCopySummary));
        OnPropertyChanged(nameof(CanCopyTranscriptAndSummary));
    }

    private void InvalidateExportPreview()
    {
        isExportPreviewInvalidated = true;
        OnPropertyChanged(nameof(ExportPreviewText));
        OnPropertyChanged(nameof(HasExportPreview));
    }

    partial void OnIsLibraryAvailableChanged(bool value)
    {
        OnPropertyChanged(nameof(HasLibraryUnavailableError));
        OnPropertyChanged(nameof(CanRetryLibrary));
        RetryLibraryCommand.NotifyCanExecuteChanged();
        RefreshDerivedState();
    }

    partial void OnIsLibraryInitializingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanRetryLibrary));
        RetryLibraryCommand.NotifyCanExecuteChanged();
        RefreshDerivedState();
    }

    partial void OnLibraryUnavailableMessageChanged(string value)
    {
        OnPropertyChanged(nameof(HasLibraryUnavailableError));
        OnPropertyChanged(nameof(CanRetryLibrary));
        RetryLibraryCommand.NotifyCanExecuteChanged();
    }

    private void OnRecordingStateChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RecordingSessionViewModel.IsRecording))
        {
            OnPropertyChanged(nameof(IsRecording));
        }

        if (e.PropertyName == nameof(RecordingSessionViewModel.IsPaused))
        {
            OnPropertyChanged(nameof(IsRecordingPaused));
        }

        if (e.PropertyName is nameof(RecordingSessionViewModel.IsRecording) or
            nameof(RecordingSessionViewModel.IsPaused))
        {
            RefreshDerivedState();
        }
    }

    private LibraryViewModel CreateLibraryViewModel(
        RecordingLibraryWorkspace workspace,
        bool attachEvents = true,
        bool watchFileSystem = true)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        var viewModel = dispatcher is null
            ? new LibraryViewModel(workspace, watchFileSystem: watchFileSystem)
            : new LibraryViewModel(workspace, dispatcher, watchFileSystem: watchFileSystem);
        if (attachEvents)
        {
            AttachLibraryViewModel(viewModel);
        }
        return viewModel;
    }

    private void AttachLibraryViewModel(LibraryViewModel viewModel)
    {
        viewModel.SelectionChanged += OnLibrarySelectionChanged;
        viewModel.StatusChanged += OnLibraryStatusChanged;
        viewModel.ErrorOccurred += OnLibraryErrorOccurred;
        viewModel.PropertyChanged += OnLibraryPropertyChanged;
    }

    private RecordingSessionViewModel CreateRecordingViewModel(
        RecordingLibrary targetLibrary,
        RecordingSessionManifestStore targetSessionStore)
    {
        var viewModel = new RecordingSessionViewModel(
            new RecordingSessionCoordinator(recorder, targetLibrary, targetSessionStore),
            recorder);
        viewModel.ConfigurePresentation(
            Settings.EnableSilenceDetection,
            Settings.SilenceThreshold,
            Settings.MicrophoneReadiness);
        return viewModel;
    }

    private void DetachLibraryViewModel(LibraryViewModel viewModel)
    {
        viewModel.SelectionChanged -= OnLibrarySelectionChanged;
        viewModel.StatusChanged -= OnLibraryStatusChanged;
        viewModel.ErrorOccurred -= OnLibraryErrorOccurred;
        viewModel.PropertyChanged -= OnLibraryPropertyChanged;
    }

    private void OnLibrarySelectionChanged(object? sender, LibrarySelectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(SelectedRecording));
        ApplyLibrarySelection(e.Selection);
    }

    private void ApplyLibrarySelection(RecordingItem? recording)
    {
        FlushTranscriptEdits();
        LoadSelectedSidecars(recording);
        RenameDraft = recording?.DisplayName ?? "";
        LastExportPath = "";
        Playback.LoadRecording(recording);
        InvalidateExportPreview();
        RefreshDerivedState();
    }

    private void OnLibraryStatusChanged(object? sender, LibraryStatusChangedEventArgs e)
    {
        if (e.IsError)
        {
            ShowError(e.Message);
        }
        else if (!string.IsNullOrWhiteSpace(e.Message))
        {
            StatusMessage = e.Message;
        }
    }

    private void OnLibraryErrorOccurred(object? sender, LibraryErrorEventArgs e) => ShowError(e.Message);

    private void OnLibraryPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LibraryViewModel.SelectedSort))
        {
            Settings.UpdateRecordingSort(Library.SelectedSort);
        }

        if (e.PropertyName is nameof(LibraryViewModel.HasRecordings) or
            nameof(LibraryViewModel.VisibleRecordingCount) or
            nameof(LibraryViewModel.HasLibraryFilter) or
            nameof(LibraryViewModel.IsBusy))
        {
            OnPropertyChanged(nameof(RecordingCountText));
            OnPropertyChanged(nameof(HasRecordings));
            OnPropertyChanged(nameof(HasLibraryFilter));
        }
    }

    private void OnSettingsPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.SelectedLanguage))
        {
            Playback.RefreshLocalization();
            Queue.RefreshLocalization();
            Library.RefreshLocalization();
            Settings.RefreshLocalization();
            Recording.RefreshLocalization();
            StatusMessage = L("LanguageChangedStatus");
            RefreshLocalizedPresentation();
        }
        else if (e.PropertyName == nameof(SettingsViewModel.ErrorMessage) && Settings.HasError)
        {
            ShowError(Settings.ErrorMessage);
        }
        else if (e.PropertyName == nameof(SettingsViewModel.StatusMessage) && !string.IsNullOrWhiteSpace(Settings.StatusMessage))
        {
            StatusMessage = Settings.StatusMessage;
        }

        switch (e.PropertyName)
        {
            case nameof(SettingsViewModel.SelectedTheme):
                RefreshThemeDependentPresentation();
                break;
            case nameof(SettingsViewModel.SelectedProvider):
            case nameof(SettingsViewModel.HasApiKeyForSelectedProvider):
                RefreshAiSettingsDependentState();
                break;
            case nameof(SettingsViewModel.SelectedSource):
                OnPropertyChanged(nameof(SourceHintText));
                OnPropertyChanged(nameof(DeviceStatusText));
                break;
            case nameof(SettingsViewModel.SelectedMicrophoneDevice):
            case nameof(SettingsViewModel.SelectedSystemDevice):
            case nameof(SettingsViewModel.MicrophoneReadiness):
                OnPropertyChanged(nameof(DeviceStatusText));
                break;
            case nameof(SettingsViewModel.CompressAudioBeforeUpload):
                OnPropertyChanged(nameof(UploadEstimateText));
                break;
        }

        if (e.PropertyName is nameof(SettingsViewModel.EnableSilenceDetection) or
            nameof(SettingsViewModel.MicrophoneReadiness))
        {
            Recording.ConfigurePresentation(
                Settings.EnableSilenceDetection,
                Settings.SilenceThreshold,
                Settings.MicrophoneReadiness);
        }

        if (e.PropertyName == nameof(SettingsViewModel.HasApiKeyForSelectedProvider) &&
            Settings.HasApiKeyForSelectedProvider)
        {
            ObserveBackgroundTask(
                Queue.ProcessAsync(),
                L("TranscriptionQueueOperation"),
                markLibraryUnavailableOnStorageFailure: true);
        }
    }

    private void OnRecordingsFolderChangeRequested(object? sender, RecordingsFolderChangeRequestedEventArgs e)
    {
        ObserveBackgroundTask(
            ChooseRecordingsFolderAsync(e.CurrentFolderPath),
            L("RecordingsFolderChangeOperation"));
    }

    private void OnQueuePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(QueueViewModel.SelectedJob):
                OnPropertyChanged(nameof(SelectedJob));
                break;
            case nameof(QueueViewModel.QueueStatusText):
                OnPropertyChanged(nameof(QueueStatusText));
                break;
            case nameof(QueueViewModel.AiProgress):
                OnPropertyChanged(nameof(AiProgress));
                break;
            case nameof(QueueViewModel.IsQueueRunning):
                OnPropertyChanged(nameof(IsQueueRunning));
                NotifyStatusPillPresentation();
                break;
            case nameof(QueueViewModel.HasQueueJobs):
                OnPropertyChanged(nameof(HasQueueJobs));
                break;
            case nameof(QueueViewModel.HasFailedJobs):
                OnPropertyChanged(nameof(HasFailedJobs));
                break;
            case nameof(QueueViewModel.HasPendingJobs):
                OnPropertyChanged(nameof(HasPendingJobs));
                break;
            case nameof(QueueViewModel.HasCancelableJob):
                OnPropertyChanged(nameof(HasCancelableJob));
                break;
            case nameof(QueueViewModel.ShowQueueBanner):
                OnPropertyChanged(nameof(ShowQueueBanner));
                RefreshQueueActionState();
                break;
        }
    }

    private void NotifyQueueForwardingProperties()
    {
        OnPropertyChanged(nameof(TranscriptionJobs));
        OnPropertyChanged(nameof(SelectedJob));
        OnPropertyChanged(nameof(QueueStatusText));
        OnPropertyChanged(nameof(AiProgress));
        OnPropertyChanged(nameof(IsQueueRunning));
        OnPropertyChanged(nameof(HasQueueJobs));
        OnPropertyChanged(nameof(HasFailedJobs));
        OnPropertyChanged(nameof(HasPendingJobs));
        OnPropertyChanged(nameof(HasCancelableJob));
        OnPropertyChanged(nameof(ShowQueueBanner));
        NotifyStatusPillPresentation();
        RefreshQueueActionState();
    }

    partial void OnLastExportPathChanged(string value)
    {
        OnPropertyChanged(nameof(HasLastExport));
        OnPropertyChanged(nameof(CanOpenLastExport));
        OnPropertyChanged(nameof(LastExportFileText));
    }

    partial void OnErrorBannerTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasErrorBanner));
    }

    partial void OnPendingRecoveryCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasPendingRecoveries));
        OnPropertyChanged(nameof(RecoveryStatusText));
    }

    partial void OnRenameDraftChanged(string value)
    {
        OnPropertyChanged(nameof(CanRename));
    }

    private void OnPlaybackSpeedPreferenceChanged(object? sender, PlaybackSpeedChangedEventArgs e)
    {
        Settings.UpdatePlaybackSpeed(e.Speed);
    }

    private void OnPlaybackNotificationRaised(object? sender, PlaybackNotificationEventArgs e)
    {
        if (e.Kind == PlaybackNotificationKind.Error)
        {
            ShowError(e.Message);
        }
        else
        {
            StatusMessage = e.Message;
        }
    }

    private void OnPlaybackPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(PlaybackViewModel.WaveformPeaks):
                OnPropertyChanged(nameof(WaveformPeaks));
                break;
            case nameof(PlaybackViewModel.IsPlaying):
                OnPropertyChanged(nameof(IsPlaying));
                break;
            case nameof(PlaybackViewModel.PlaybackSpeed):
                OnPropertyChanged(nameof(PlaybackSpeed));
                break;
            case nameof(PlaybackViewModel.PlaybackPositionSeconds):
                OnPropertyChanged(nameof(PlaybackPositionSeconds));
                break;
            case nameof(PlaybackViewModel.TrimStartSeconds):
                OnPropertyChanged(nameof(TrimStartSeconds));
                break;
            case nameof(PlaybackViewModel.TrimEndSeconds):
                OnPropertyChanged(nameof(TrimEndSeconds));
                break;
            case nameof(PlaybackViewModel.PlayButtonText):
                OnPropertyChanged(nameof(PlayButtonText));
                break;
            case nameof(PlaybackViewModel.PlaybackPositionText):
                OnPropertyChanged(nameof(PlaybackPositionText));
                break;
            case nameof(PlaybackViewModel.TrimRangeText):
                OnPropertyChanged(nameof(TrimRangeText));
                break;
            case nameof(PlaybackViewModel.HasActiveTrim):
                OnPropertyChanged(nameof(HasActiveTrim));
                break;
            case nameof(PlaybackViewModel.SelectedRecordingDurationSeconds):
                OnPropertyChanged(nameof(SelectedRecordingDurationSeconds));
                break;
            case nameof(PlaybackViewModel.SelectedRecordingTitle):
                OnPropertyChanged(nameof(SelectedRecordingTitle));
                break;
            case nameof(PlaybackViewModel.SelectedRecordingPath):
                OnPropertyChanged(nameof(SelectedRecordingPath));
                break;
            case nameof(PlaybackViewModel.SelectedRecordingMeta):
                OnPropertyChanged(nameof(SelectedRecordingMeta));
                break;
            case nameof(PlaybackViewModel.CanPlaySelected):
                OnPropertyChanged(nameof(CanPlaySelected));
                break;
        }

        if (e.PropertyName is nameof(PlaybackViewModel.TrimStartSeconds) or
            nameof(PlaybackViewModel.TrimEndSeconds) or
            nameof(PlaybackViewModel.HasActiveTrim))
        {
            OnPropertyChanged(nameof(TranscribeHelpText));
            OnPropertyChanged(nameof(UploadEstimateText));
        }
    }

    [RelayCommand]
    private async Task ToggleRecordingAsync()
    {
        if (IsBusy || shuttingDown || !await recordingLifecycleGate.WaitAsync(0))
        {
            return;
        }

        try
        {
            if (IsRecording)
            {
                await StopRecordingSessionAsync();
            }
            else
            {
                await StartRecordingSessionAsync();
            }
        }
        finally
        {
            recordingLifecycleGate.Release();
        }
    }

    [RelayCommand]
    private async Task PauseResumeRecordingAsync()
    {
        if (!IsRecording || IsBusy || shuttingDown || !await recordingLifecycleGate.WaitAsync(0))
        {
            return;
        }

        try
        {
            if (IsRecordingPaused)
            {
                await Recording.ResumeAsync(lifetimeCancellation.Token);
                ShowSleepResumePrompt = false;
                StatusMessage = L("RecordingResumed");
            }
            else
            {
                await Recording.PauseAsync(
                    RecordingPauseReason.Manual,
                    lifetimeCancellation.Token);
                ShowSleepResumePrompt = false;
                StatusMessage = L("RecordingPaused");
            }
        }
        catch (InsufficientRecordingSpaceException exception)
        {
            ShowError(FormatInsufficientRecordingSpace(exception));
            RefreshDerivedState();
        }
        catch (Exception ex)
        {
            await PreserveFailedRecordingSessionAsync(ex, "Recording was stopped", "RecordingWasStopped");
        }
        finally
        {
            recordingLifecycleGate.Release();
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (Settings.RefreshAudioDevicesCommand.CanExecute(null))
        {
            Settings.RefreshAudioDevicesCommand.Execute(null);
        }

        await InitializeAsync();
        if (IsLibraryAvailable)
        {
            StatusMessage = L("HistoryRefreshed");
        }
    }

    [RelayCommand(CanExecute = nameof(CanRetryLibrary))]
    private Task RetryLibraryAsync()
    {
        return InitializeAsync();
    }

    [RelayCommand]
    private async Task ImportAudioAsync()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = L("ImportAudioDialogTitle"),
            Filter = L("AudioFileDialogFilter"),
            Multiselect = true,
            CheckFileExists = true
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        await ImportAudioFilesAsync(dialog.FileNames);
    }

    public async Task ImportAudioFilesAsync(IEnumerable<string> sourcePaths)
    {
        if (IsRecording || IsBusy)
        {
            ShowError(L("StopBeforeImportingAudio"));
            return;
        }

        var paths = sourcePaths
            .Where(File.Exists)
            .Where(path => Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase) ||
                           Path.GetExtension(path).Equals(".mp3", StringComparison.OrdinalIgnoreCase) ||
                           Path.GetExtension(path).Equals(".m4a", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (paths.Count == 0)
        {
            ShowError(L("ChooseAudioFilesToImport"));
            return;
        }

        IsBusy = true;
        var importedIds = new List<Guid>();
        var failures = new List<string>();
        try
        {
            foreach (var path in paths)
            {
                try
                {
                    lifetimeCancellation.Token.ThrowIfCancellationRequested();
                    var imported = await Library.ImportAudioAsync(
                        path,
                        Path.GetFileNameWithoutExtension(path),
                        lifetimeCancellation.Token);
                    importedIds.Add(imported.Id);
                }
                catch (OperationCanceledException) when (lifetimeCancellation.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    failures.Add($"{Path.GetFileName(path)}: {ex.Message}");
                }
            }
        }
        finally
        {
            IsBusy = false;
        }

        if (importedIds.Count > 0)
        {
            SelectedRecording = Library.Recordings.FirstOrDefault(item => item.Id == importedIds[^1]);
            StatusMessage = F(
                importedIds.Count == 1 ? "ImportedAudioFileOne" : "ImportedAudioFileMany",
                importedIds.Count);
        }

        if (failures.Count > 0)
        {
            ShowError(F(
                failures.Count == 1 ? "ImportFailureOne" : "ImportFailureMany",
                failures.Count,
                failures[0]));
        }
    }

    private async Task ChooseRecordingsFolderAsync(string currentFolderPath)
    {
        if (!CanChangeLibraryFolder)
        {
            ShowError(L("StopBeforeChangingFolder"));
            return;
        }

        using var dialog = new Forms.FolderBrowserDialog
        {
            Description = L("ChooseRecordingsFolderDescription"),
            UseDescriptionForTitle = true,
            SelectedPath = currentFolderPath
        };

        if (dialog.ShowDialog() != Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath))
        {
            return;
        }

        if (Path.GetFullPath(dialog.SelectedPath).Equals(
                Path.GetFullPath(library.FolderPath),
                StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        TranscriptionQueueService? candidateQueue = null;
        QueueViewModel? candidateQueueViewModel = null;
        LibraryViewModel? candidateLibraryViewModel = null;
        RecordingSessionViewModel? candidateRecordingSession = null;
        try
        {
            // Fully initialize and preflight the candidate folder before
            // shutting down the live queue. A bad/offline folder therefore
            // cannot leave this view model pointing at disposed services.
            await ValidateRecordingFolderAsync(dialog.SelectedPath, lifetimeCancellation.Token);
            var candidateLibrary = new RecordingLibrary(dialog.SelectedPath);
            var candidateWorkspace = new RecordingLibraryWorkspace(candidateLibrary, loadImmediately: false);
            candidateLibraryViewModel = CreateLibraryViewModel(
                candidateWorkspace,
                attachEvents: false,
                watchFileSystem: false);
            candidateLibraryViewModel.SelectedSort = Settings.RecordingSort;
            await candidateLibraryViewModel.RefreshAsync(lifetimeCancellation.Token);
            var candidateSessionStore = new RecordingSessionManifestStore(dialog.SelectedPath);
            candidateRecordingSession = CreateRecordingViewModel(
                candidateLibrary,
                candidateSessionStore);
            var candidateRecoveryService = new RecordingRecoveryService(
                candidateLibrary,
                candidateSessionStore);
            var candidateJobStore = new TranscriptionJobStore(dialog.SelectedPath);
            candidateQueue = CreateQueueService(
                candidateLibrary,
                candidateJobStore,
                reconcileInterruptedJobs: false);
            await Task.Run(
                () => candidateQueue.ReconcileInterruptedJobs(),
                lifetimeCancellation.Token);
            candidateQueueViewModel = CreateQueueViewModel(candidateQueue);

            var oldQueue = Queue;
            var oldLibraryViewModel = Library;
            var queueShutdownWarning = await ShutdownQueueWithTimeoutAsync(oldQueue);
            oldQueue.PropertyChanged -= OnQueuePropertyChanged;
            oldQueue.StateApplied -= OnQueueStateApplied;
            DetachLibraryViewModel(oldLibraryViewModel);

            library = candidateLibrary;
            AttachLibraryViewModel(candidateLibraryViewModel);
            Library = candidateLibraryViewModel;
            Library.StartWatching();
            candidateLibraryViewModel = null;
            OnPropertyChanged(nameof(Library));
            OnPropertyChanged(nameof(SelectedRecording));
            ApplyLibrarySelection(Library.SelectedRecording);
            sessionStore = candidateSessionStore;
            Recording.PropertyChanged -= OnRecordingStateChanged;
            Recording.Dispose();
            Recording = candidateRecordingSession;
            candidateRecordingSession = null;
            Recording.PropertyChanged += OnRecordingStateChanged;
            OnPropertyChanged(nameof(Recording));
            OnPropertyChanged(nameof(IsRecording));
            OnPropertyChanged(nameof(IsRecordingPaused));
            recoveryService = candidateRecoveryService;
            jobStore = candidateJobStore;
            candidateQueue = null;
            Queue = candidateQueueViewModel;
            candidateQueueViewModel = null;
            queueStorageInitialized = true;
            OnPropertyChanged(nameof(Queue));
            NotifyQueueForwardingProperties();

            Settings.CommitRecordingsFolderChange(dialog.SelectedPath);
            configuredFolderInitializationError = null;
            SetLibraryAvailable();
            LoadJobs();
            await RefreshPendingRecoveryCountAsync(lifetimeCancellation.Token);
            RefreshDerivedState();
            await oldLibraryViewModel.DisposeAsync();
            await oldQueue.DisposeAsync();
            if (Queue.AllJobs.Any(job => job.Status == TranscriptionJobStatus.Queued))
            {
                ObserveBackgroundTask(
                    Queue.ProcessAsync(),
                    L("TranscriptionQueueOperation"),
                    markLibraryUnavailableOnStorageFailure: true);
            }
            StatusMessage = string.IsNullOrWhiteSpace(queueShutdownWarning)
                ? L("RecordingsFolderChanged")
                : F("RecordingsFolderChangedWithWarning", queueShutdownWarning);
        }
        catch (Exception ex)
        {
            candidateRecordingSession?.Dispose();
            if (candidateLibraryViewModel is not null)
            {
                DetachLibraryViewModel(candidateLibraryViewModel);
                await candidateLibraryViewModel.DisposeAsync();
            }

            if (candidateQueueViewModel is not null)
            {
                try
                {
                    await candidateQueueViewModel.DisposeAsync();
                }
                catch
                {
                    // Candidate cleanup must not hide the actionable folder error.
                }
            }
            else if (candidateQueue is not null)
            {
                try
                {
                    await candidateQueue.DisposeAsync();
                }
                catch
                {
                    // Candidate cleanup must not hide the actionable folder error.
                }
            }

            ReportOperationFailure(
                L("RecordingsFolderChangeOperation"),
                ex,
                markLibraryUnavailableOnStorageFailure: false);
        }
    }

    [RelayCommand]
    private async Task TranscribeSelectedAsync()
    {
        var recording = SelectedRecording;
        if (recording is null || IsBusy)
        {
            return;
        }

        if (!HasApiKeyForSelectedProvider)
        {
            StatusMessage = F("AddProviderKeyToTranscribe", Settings.SelectedProvider.ToDisplayName());
            return;
        }

        var result = Queue.Enqueue(
            recording,
            Settings.SelectedProvider,
            replacingExistingTranscript: File.Exists(recording.TranscriptPath),
            trimStartSeconds: TrimStartSeconds,
            trimEndSeconds: TrimEndSeconds);
        if (!result.Enqueued)
        {
            StatusMessage = F("RecordingAlreadyQueued", recording.DisplayName);
            LoadJobs();
            return;
        }

        LoadJobs();
        StatusMessage = F(
            "QueuedRecordingWithRange",
            recording.DisplayName,
            FormatTranscriptionRange(recording, result.Job));
        await Queue.ProcessAsync();
    }

    [RelayCommand]
    private void CancelJob(TranscriptionJob? job)
    {
        job ??= Queue.AllJobs.FirstOrDefault(item => item.Status == TranscriptionJobStatus.Running)
            ?? Queue.AllJobs.Where(item => item.Status == TranscriptionJobStatus.Queued)
                .OrderBy(item => item.QueuedAt == default ? item.StartedAt : item.QueuedAt)
                .FirstOrDefault();
        if (job is null)
        {
            StatusMessage = L("NoQueuedTranscriptionToCancel");
            return;
        }

        var cancellationRequested = Queue.Cancel(job);
        LoadJobs();
        StatusMessage = cancellationRequested
            ? F("CancellationRequested", job.RecordingName)
            : L("TranscriptionJobNoLongerActive");
    }

    [RelayCommand]
    private async Task RetryJobAsync(TranscriptionJob? job)
    {
        if (job is null)
        {
            job = Queue.AllJobs.FirstOrDefault(item => item.Status == TranscriptionJobStatus.Failed);
        }

        if (job is null)
        {
            StatusMessage = L("NoFailedJobSelected");
            return;
        }

        try
        {
            var result = Queue.Retry(job);
            StatusMessage = result.Enqueued
                ? F("QueuedRetry", result.Job.RecordingName)
                : L("JobCouldNotBeRetried");
            LoadJobs();
            await Queue.ProcessAsync();
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    [RelayCommand]
    private async Task SummarizeSelectedAsync()
    {
        var recording = SelectedRecording;
        if (recording is null || IsBusy)
        {
            return;
        }

        var transcript = TranscriptText.Trim();
        if (string.IsNullOrWhiteSpace(transcript))
        {
            StatusMessage = L("TranscriptIsEmpty");
            return;
        }

        if (!HasApiKey(AIProvider.OpenAI))
        {
            ShowError(L("OpenAIKeyRequiredForSummary"));
            return;
        }

        if (!FlushTranscriptEdits())
        {
            return;
        }

        IsBusy = true;
        StatusMessage = L("StatusSummarizing");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCancellation.Token);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            var response = await aiService.SummarizeAsync(transcript, timeout.Token);
            if (string.IsNullOrWhiteSpace(response.Markdown))
            {
                throw new InvalidOperationException(
                    L("ProviderReturnedEmptySummary"));
            }

            library.WriteSummary(response.Markdown, recording);
            if (SelectedRecording?.Id == recording.Id)
            {
                SummaryText = response.Markdown;
            }
            StatusMessage = L("SummaryReady");
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void SaveTranscript()
    {
        if (SelectedRecording is null || !FlushTranscriptEdits())
        {
            return;
        }

        StatusMessage = L("TranscriptSaved");
        ObserveBackgroundTask(
            Library.RefreshAsync(lifetimeCancellation.Token),
            L("RecordingLibraryOperation"),
            markLibraryUnavailableOnStorageFailure: true);
    }

    [RelayCommand]
    private void ExportTranscript()
    {
        if (SelectedRecording is null || !FlushTranscriptEdits())
        {
            return;
        }

        try
        {
            var path = TranscriptExporter.Export(
                SelectedRecording,
                TranscriptText,
                TranscriptSegments,
                SelectedExportFormat,
                CurrentTranscriptExportLabels(SelectedRecording.Source));
            LastExportPath = path;
            StatusMessage = F("ExportedFile", Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    [RelayCommand]
    private void OpenLastExport()
    {
        if (!HasLastExport)
        {
            StatusMessage = L("NoExportFileFound");
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = LastExportPath,
            UseShellExecute = true
        });
        StatusMessage = L("OpenedExport");
    }

    [RelayCommand]
    private void OpenLastExportFolder()
    {
        if (!HasLastExport)
        {
            StatusMessage = L("NoExportFileFound");
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"/select,\"{LastExportPath}\"",
            UseShellExecute = true
        });
        StatusMessage = L("OpenedExportInExplorer");
    }

    [RelayCommand]
    private void ResetTrim()
    {
        if (Playback.ResetTrimCommand.CanExecute(null))
        {
            Playback.ResetTrimCommand.Execute(null);
        }
    }

    [RelayCommand]
    private void SaveTrimmedCopy()
    {
        if (Playback.SaveTrimmedCopyCommand.CanExecute(null))
        {
            Playback.SaveTrimmedCopyCommand.Execute(null);
        }
    }

    [RelayCommand]
    private void JumpToSegment(TranscriptSegment? segment)
    {
        if (Playback.JumpToSegmentCommand.CanExecute(segment))
        {
            Playback.JumpToSegmentCommand.Execute(segment);
        }
    }

    [RelayCommand]
    private void CopyTranscript()
    {
        CopyToClipboard(TranscriptText, L("TranscriptCopied"), L("TranscriptIsEmpty"));
    }

    [RelayCommand]
    private void CopySummary()
    {
        CopyToClipboard(SummaryText, L("SummaryCopied"), L("SummaryIsEmpty"));
    }

    [RelayCommand]
    private void CopyTranscriptAndSummary()
    {
        var combined = TranscriptClipboardText.Compose(
            L("Transcript"),
            TranscriptText,
            L("Summary"),
            SummaryText);
        CopyToClipboard(
            combined,
            L("TranscriptAndSummaryCopied"),
            L("TranscriptAndSummaryEmpty"));
    }

    [RelayCommand]
    private void CopyRecordingPath(RecordingItem? recording)
    {
        recording ??= SelectedRecording;
        CopyToClipboard(recording?.AudioPath ?? "", L("RecordingPathCopied"), L("NoRecordingIsSelected"));
    }

    [RelayCommand]
    private async Task ApplyRenameAsync()
    {
        if (SelectedRecording is null || string.IsNullOrWhiteSpace(RenameDraft) || !CanMutateSelectedRecording)
        {
            return;
        }

        try
        {
            if (!FlushTranscriptEdits())
            {
                return;
            }

            var renamed = await Library.RenameSelectedAsync(RenameDraft, lifetimeCancellation.Token);
            SelectedRecording = Library.Recordings.FirstOrDefault(item => item.Id == renamed.Id) ?? renamed;
            StatusMessage = F("RenamedRecording", renamed.DisplayName);
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    [RelayCommand]
    private Task DeleteSelectedAsync()
    {
        return DeleteRecordingAsync(SelectedRecording);
    }

    [RelayCommand]
    private async Task DeleteRecordingAsync(RecordingItem? recording)
    {
        if (recording is null)
        {
            return;
        }

        if (Queue.HasPendingJobForRecording(recording.Id))
        {
            ShowError(L("CancelTranscriptionBeforeDelete"));
            return;
        }

        try
        {
            var result = System.Windows.MessageBox.Show(
                F("DeleteRecordingPrompt", recording.DisplayName),
                L("DeleteRecordingTitle"),
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning,
                System.Windows.MessageBoxResult.No);
            if (result != System.Windows.MessageBoxResult.Yes)
            {
                StatusMessage = L("DeleteCancelled");
                return;
            }

            if (SelectedRecording?.Id == recording.Id && !FlushTranscriptEdits())
            {
                return;
            }

            StopPlayback();
            await Library.DeleteAsync(recording, lifetimeCancellation.Token);
            Queue.DeleteJobsForRecording(recording.Id);
            if (SelectedRecording?.Id == recording.Id)
            {
                SelectedRecording = null;
                TranscriptText = "";
                SummaryText = "";
            }

            LoadJobs();
            StatusMessage = L("RecordingDeleted");
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    [RelayCommand]
    private void OpenFolder()
    {
        Directory.CreateDirectory(library.FolderPath);
        Process.Start(new ProcessStartInfo
        {
            FileName = library.FolderPath,
            UseShellExecute = true
        });
        StatusMessage = L("OpenedRecordingsFolder");
    }

    [RelayCommand]
    private void OpenRecordingInExplorer(RecordingItem? recording)
    {
        recording ??= SelectedRecording;
        if (recording is null)
        {
            StatusMessage = L("NoRecordingIsSelected");
            return;
        }

        if (SelectedRecording?.Id != recording.Id)
        {
            SelectedRecording = Library.Recordings.FirstOrDefault(item => item.Id == recording.Id) ?? recording;
        }

        var folder = GetExistingRecordingFolder(recording);
        if (folder is null)
        {
            StatusMessage = L("RecordingFolderNotFound");
            return;
        }

        if (File.Exists(recording.AudioPath))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{recording.AudioPath}\"",
                UseShellExecute = true
            });
            StatusMessage = L("OpenedRecordingInExplorer");
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = folder,
            UseShellExecute = true
        });
        StatusMessage = L("OpenedRecordingFolder");
    }

    [RelayCommand]
    private void TogglePlayback()
    {
        if (Playback.TogglePlaybackCommand.CanExecute(null))
        {
            Playback.TogglePlaybackCommand.Execute(null);
        }
    }

    public void SaveWindowBounds(double width, double height)
    {
        Settings.SaveWindowBounds(width, height);
    }

    private async Task StartRecordingSessionAsync()
    {
        if (!IsLibraryAvailable)
        {
            ShowError(string.IsNullOrWhiteSpace(LibraryUnavailableMessage)
                ? L("RecordingLibraryUnavailable")
                : LibraryUnavailableMessage);
            return;
        }

        if (Settings.SelectedSource is AudioSource.Microphone or AudioSource.MicAndSystem && !Settings.MicrophoneReadiness.CanRecord)
        {
            ShowError(LocalizedDisplayNames.AudioDeviceReadiness(Settings.MicrophoneReadiness.Message));
            RefreshDerivedState();
            return;
        }

        try
        {
            _ = await Recording.StartAsync(
                Settings.SelectedSource,
                CurrentCaptureOptions(),
                lifetimeCancellation.Token);
            ShowSleepResumePrompt = false;
            StatusMessage = F("RecordingSourceActive", LocalizedDisplayNames.AudioSource(Settings.SelectedSource));
        }
        catch (InsufficientRecordingSpaceException exception)
        {
            ShowError(FormatInsufficientRecordingSpace(exception));
            RefreshDerivedState();
        }
        catch (Exception ex)
        {
            await PreserveFailedRecordingSessionAsync(ex, "Recording could not start", "RecordingCouldNotStart");
        }
    }

    private async Task StopRecordingSessionAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var result = await Recording.StopAsync();

            ResetRecordingState();
            await Library.RefreshAsync(lifetimeCancellation.Token);
            SelectedRecording = Library.Recordings.FirstOrDefault(item => item.Id == result.Recording.Id)
                ?? result.Recording;
            StatusMessage = result.CleanupWarnings.Count == 0
                ? L("RecordingSaved")
                : F("RecordingSavedCleanupWarning", result.CleanupWarnings[0]);
        }
        catch (Exception ex)
        {
            await PreserveFailedRecordingSessionAsync(
                ex,
                "The recording could not be finalized",
                "RecordingCouldNotBeFinalized");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public Task ToggleRecordingFromShellAsync() => ToggleRecordingAsync();

    public async Task HandleSystemSuspendAsync()
    {
        if (!IsRecording || IsRecordingPaused || IsBusy)
        {
            return;
        }

        await recordingLifecycleGate.WaitAsync();
        try
        {
            if (!IsRecording || IsRecordingPaused || IsBusy)
            {
                return;
            }

            await Recording.PauseAsync(
                RecordingPauseReason.SystemSleep,
                lifetimeCancellation.Token);
            ShowSleepResumePrompt = false;
            StatusMessage = L("RecordingPausedForSleep");
        }
        catch (Exception ex)
        {
            await PreserveFailedRecordingSessionAsync(
                ex,
                "Recording stopped while Windows was preparing to sleep",
                "RecordingStoppedPreparingForSleep");
        }
        finally
        {
            recordingLifecycleGate.Release();
        }
    }

    public async Task HandleSystemResumeAsync()
    {
        await recordingLifecycleGate.WaitAsync();
        try
        {
            if (!IsRecording || !IsRecordingPaused || IsBusy ||
                Recording.PauseReason != RecordingPauseReason.SystemSleep)
            {
                return;
            }

            ShowSleepResumePrompt = true;
            StatusMessage = L("RecordingPausedAfterWake");
        }
        finally
        {
            recordingLifecycleGate.Release();
        }
    }

    private void LoadSelectedSidecars(RecordingItem? recording = null)
    {
        recording ??= SelectedRecording;
        transcriptAutosaveTimer.Stop();
        var version = Interlocked.Increment(ref sidecarLoadVersion);
        var previousCancellation = Interlocked.Exchange(ref sidecarLoadCancellation, null);
        previousCancellation?.Cancel();

        transcriptDraftRecording = recording;
        transcriptDraftLibrary = recording is null ? null : library;
        ApplySelectedSidecars("", "", []);
        SetTranscriptSaveState(dirty: false, saving: false);
        SetTranscriptLoading(recording is not null && !lifetimeCancellation.IsCancellationRequested);
        if (recording is null || lifetimeCancellation.IsCancellationRequested)
        {
            sidecarLoadTask = Task.CompletedTask;
            return;
        }

        var nextCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCancellation.Token);
        sidecarLoadCancellation = nextCancellation;
        var selectedLibrary = library;
        sidecarLoadTask = LoadSelectedSidecarsAsync(
            recording,
            selectedLibrary,
            version,
            nextCancellation);
    }

    private async Task LoadSelectedSidecarsAsync(
        RecordingItem recording,
        RecordingLibrary selectedLibrary,
        long version,
        CancellationTokenSource cancellation)
    {
        var cancellationToken = cancellation.Token;
        try
        {
            var content = await Task.Run(
                () =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var transcript = ReadTextIfExists(recording.TranscriptPath);
                    cancellationToken.ThrowIfCancellationRequested();
                    var summary = ReadTextIfExists(recording.SummaryPath);
                    cancellationToken.ThrowIfCancellationRequested();
                    var segments = selectedLibrary.LoadTranscriptSegments(recording);
                    cancellationToken.ThrowIfCancellationRequested();
                    return new SelectedSidecars(transcript, summary, segments);
                },
                cancellationToken);

            if (version != Volatile.Read(ref sidecarLoadVersion) ||
                SelectedRecording?.Id != recording.Id)
            {
                return;
            }

            ApplySelectedSidecars(content.Transcript, content.Summary, content.Segments);
            SetTranscriptSaveState(dirty: false, saving: false);
            SetTranscriptLoading(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (version == Volatile.Read(ref sidecarLoadVersion) &&
                SelectedRecording?.Id == recording.Id)
            {
                SetTranscriptLoading(false);
                ShowError(exception.Message);
            }
        }
        finally
        {
            _ = Interlocked.CompareExchange(ref sidecarLoadCancellation, null, cancellation);
            cancellation.Dispose();
        }
    }

    private void ApplySelectedSidecars(
        string transcript,
        string summary,
        IReadOnlyList<TranscriptSegment> segments)
    {
        suppressTranscriptChangeTracking = true;
        try
        {
            TranscriptText = transcript;
            SummaryText = summary;
            TranscriptSegments = new ObservableCollection<TranscriptSegment>(segments);
        }
        finally
        {
            suppressTranscriptChangeTracking = false;
        }
    }

    private void OnTranscriptAutosaveTick(object? sender, EventArgs e)
    {
        transcriptAutosaveTimer.Stop();
        FlushTranscriptEdits();
    }

    /// <summary>
    /// Commits the current text draft synchronously. Selection changes and app
    /// shutdown call this before replacing or disposing the editor state, which
    /// closes the debounce window where a recent keystroke could otherwise be lost.
    /// </summary>
    public bool FlushTranscriptEdits()
    {
        transcriptAutosaveTimer.Stop();
        if (!IsTranscriptDirty)
        {
            return true;
        }

        var recording = transcriptDraftRecording;
        var targetLibrary = transcriptDraftLibrary;
        if (recording is null || targetLibrary is null)
        {
            return false;
        }

        SetTranscriptSaveState(dirty: true, saving: true);
        try
        {
            // TranscriptText is the canonical editable representation. Timestamp
            // segments are provider output retained for navigation and SRT only.
            targetLibrary.WriteTranscript(TranscriptText, recording);
            if (ReferenceEquals(targetLibrary, library))
            {
                Library.InvalidateTranscriptCache(recording.Id);
            }

            SetTranscriptSaveState(dirty: false, saving: false);
            return true;
        }
        catch (Exception exception)
        {
            SetTranscriptSaveState(dirty: true, saving: false);
            ShowError(exception.Message);
            return false;
        }
    }

    private void SetTranscriptSaveState(bool dirty, bool saving)
    {
        var dirtyChanged = isTranscriptDirty != dirty;
        var savingChanged = isTranscriptSaving != saving;
        if (!dirtyChanged && !savingChanged)
        {
            return;
        }

        isTranscriptDirty = dirty;
        isTranscriptSaving = saving;
        if (dirtyChanged)
        {
            OnPropertyChanged(nameof(IsTranscriptDirty));
        }

        if (savingChanged)
        {
            OnPropertyChanged(nameof(IsTranscriptSaving));
        }

        OnPropertyChanged(nameof(TranscriptSaveStatusText));
        OnPropertyChanged(nameof(CanSaveTranscript));
        OnPropertyChanged(nameof(StatusPillText));
        OnPropertyChanged(nameof(StatusPillBackgroundBrush));
        OnPropertyChanged(nameof(StatusPillBorderBrush));
        OnPropertyChanged(nameof(StatusPillForegroundBrush));
    }

    private void SetTranscriptLoading(bool value)
    {
        if (isTranscriptLoading == value)
        {
            return;
        }

        isTranscriptLoading = value;
        OnPropertyChanged(nameof(IsTranscriptLoading));
        OnPropertyChanged(nameof(CanSaveTranscript));
    }

    private void LoadJobs()
    {
        try
        {
            _ = Queue.RefreshFromStore();
        }
        catch (Exception exception)
        {
            ReportOperationFailure(
                L("TranscriptionQueueOperation"),
                exception,
                markLibraryUnavailableOnStorageFailure: true);
        }
    }

    private TranscriptionQueueService CreateQueueService(bool reconcileInterruptedJobs = true)
    {
        return CreateQueueService(library, jobStore, reconcileInterruptedJobs);
    }

    private TranscriptionQueueService CreateQueueService(
        RecordingLibrary targetLibrary,
        TranscriptionJobStore targetJobStore,
        bool reconcileInterruptedJobs = true)
    {
        return new TranscriptionQueueService(
            targetLibrary,
            targetJobStore,
            aiService,
            Settings.HasApiKey,
            new TranscriptionAudioPreparer(
                shouldCompress: () => Settings.CompressAudioBeforeUpload),
            isAutomaticTitleEnabled: () => Settings.AutoNameRecordings,
            reconcileInterruptedJobsOnConstruction: reconcileInterruptedJobs);
    }

    private QueueViewModel CreateQueueViewModel(TranscriptionQueueService service)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        var viewModel = new QueueViewModel(
            service,
            action =>
            {
                if (dispatcher is null || dispatcher.CheckAccess())
                {
                    action();
                }
                else if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                {
                    dispatcher.BeginInvoke(action, DispatcherPriority.Background);
                }
            });
        viewModel.PropertyChanged += OnQueuePropertyChanged;
        viewModel.StateApplied += OnQueueStateApplied;
        return viewModel;
    }

    private void OnQueueStateApplied(object? sender, TranscriptionQueueStateChangedEventArgs state)
    {
        ObserveBackgroundTask(
            ApplyQueueStateAsync(state),
            L("TranscriptionQueueOperation"),
            markLibraryUnavailableOnStorageFailure: true);
    }

    private async Task ApplyQueueStateAsync(TranscriptionQueueStateChangedEventArgs state)
    {
        var selectedRecordingId = SelectedRecording?.Id;
        if (state.Stage == TranscriptionQueueStage.Completed)
        {
            await Library.RefreshAsync(lifetimeCancellation.Token);
            if (selectedRecordingId is { } recordingId)
            {
                SelectedRecording = Library.AllRecordings.FirstOrDefault(recording => recording.Id == recordingId);
            }

            LoadSelectedSidecars();
            StatusMessage = Queue.QueueStatusText;
        }
        else if (state.Stage == TranscriptionQueueStage.Failed)
        {
            ShowError(Queue.QueueStatusText);
        }
        else if (state.Stage is TranscriptionQueueStage.Cancelled or TranscriptionQueueStage.Requeued)
        {
            StatusMessage = Queue.QueueStatusText;
        }
    }

    private void RefreshPendingRecoveryCount()
    {
        ObserveBackgroundTask(
            RefreshPendingRecoveryCountAsync(lifetimeCancellation.Token),
            L("RecordingRecoveryOperation"),
            markLibraryUnavailableOnStorageFailure: true);
    }

    private async Task RefreshPendingRecoveryCountAsync(CancellationToken cancellationToken)
    {
        var manifests = await Task.Run(sessionStore.LoadAll, cancellationToken);
        foreach (var committed in manifests.Where(
                     manifest => manifest.State == RecordingSessionState.Committed))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                _ = await recoveryService.RecoverAsync(committed, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                Trace.TraceWarning(
                    "Committed recording cleanup will be retried: {0}",
                    exception.Message);
            }
        }

        var refreshed = await Task.Run(sessionStore.LoadAll, cancellationToken);
        PendingRecoveryCount = refreshed.Count(
            manifest => manifest.State != RecordingSessionState.Committed);
    }

    [RelayCommand]
    private async Task RecoverRecordingsAsync()
    {
        _ = await RecoverInterruptedRecordingsAsync();
    }

    public async Task<int> RecoverInterruptedRecordingsAsync()
    {
        if (IsRecording || IsBusy)
        {
            return 0;
        }

        if (PendingRecoveryCount == 0)
        {
            RefreshPendingRecoveryCount();
            return 0;
        }

        IsBusy = true;
        RecordingRecoveryBatchResult result;
        try
        {
            result = await recoveryService.RecoverPendingAsync(lifetimeCancellation.Token);
        }
        catch (OperationCanceledException) when (lifetimeCancellation.IsCancellationRequested)
        {
            return 0;
        }
        finally
        {
            IsBusy = false;
            try
            {
                await Library.RefreshAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                ShowError(F("TranscriptSearchFailed", ex.Message));
            }
            RefreshPendingRecoveryCount();
        }

        var recoveredRecording = result.Items
            .LastOrDefault(item => item.IsRecovered && item.Recording is not null)
            ?.Recording;
        if (recoveredRecording is not null)
        {
            SelectedRecording = Library.Recordings.FirstOrDefault(
                recording => recording.Id == recoveredRecording.Id) ?? recoveredRecording;
        }

        var firstWarning = result.Items.SelectMany(item => item.Warnings).FirstOrDefault();
        if (result.FailedCount > 0)
        {
            var firstError = result.Failures.FirstOrDefault()?.ErrorMessage;
            ShowError(F(
                "RecoveryPartialFailure",
                result.RecoveredCount,
                result.FailedCount,
                firstError));
        }
        else if (!string.IsNullOrWhiteSpace(firstWarning))
        {
            ShowError(F("RecoveryCompletedWithWarning", result.RecoveredCount, firstWarning));
        }
        else if (result.RecoveredCount > 0)
        {
            StatusMessage = F(
                result.RecoveredCount == 1 ? "RecoveredRecordingOne" : "RecoveredRecordingMany",
                result.RecoveredCount);
        }

        return result.RecoveredCount;
    }

    private void OnCaptureFaulted(AudioCaptureFault fault)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return;
        }

        dispatcher.BeginInvoke(
            new Action(() => ObserveBackgroundTask(
                HandleCaptureFaultAsync(fault),
                L("RecordingCaptureFailureOperation"),
                markLibraryUnavailableOnStorageFailure: true)),
            DispatcherPriority.Send);
    }

    private async Task HandleCaptureFaultAsync(AudioCaptureFault fault)
    {
        ShowError(fault.Message);
        if (!IsRecording || IsBusy || Interlocked.Exchange(ref handlingCaptureFault, 1) != 0)
        {
            return;
        }

        try
        {
            await recordingLifecycleGate.WaitAsync();
            try
            {
                if (IsRecording && !IsBusy)
                {
                    await StopRecordingSessionAsync();
                }
            }
            finally
            {
                recordingLifecycleGate.Release();
            }
        }
        finally
        {
            Interlocked.Exchange(ref handlingCaptureFault, 0);
        }
    }

    private void ResetRecordingState()
    {
        ShowSleepResumePrompt = false;
        RefreshDerivedState();
    }

    private async Task PreserveFailedRecordingSessionAsync(
        Exception error,
        string diagnosticContext,
        string displayContextKey)
    {
        string? preservationFailure = null;
        try
        {
            _ = await Recording.PreserveFailedSessionAsync(
                $"{diagnosticContext}. {error.Message}",
                CancellationToken.None);
        }
        catch (Exception preserveError)
        {
            preservationFailure = preserveError.Message;
        }

        ResetRecordingState();
        RefreshPendingRecoveryCount();
        var preservationDetail = string.IsNullOrWhiteSpace(preservationFailure)
            ? L("AudioPreservedForRecovery")
            : F("RecoveryFilesNeedAttention", preservationFailure);
        ShowError(F(
            "RecordingFailureWithRecoveryDetail",
            L(displayContextKey),
            preservationDetail,
            UserFacingRecordingError(error)));
    }

    private void StopPlayback()
    {
        Playback.StopPlayback();
        RefreshDerivedState();
    }

    private AudioCaptureOptions CurrentCaptureOptions()
    {
        return new AudioCaptureOptions
        {
            MicrophoneDeviceId = Settings.SelectedMicrophoneDevice?.Id,
            SystemDeviceId = Settings.SelectedSystemDevice?.Id
        };
    }

    private void RefreshLocalizedPresentation()
    {
        OnPropertyChanged(nameof(RecordingCountText));
        OnPropertyChanged(nameof(RecoveryStatusText));
        OnPropertyChanged(nameof(QueueStatusText));
        OnPropertyChanged(nameof(PlayButtonText));
        InvalidateExportPreview();
        RefreshDerivedState();
    }

    private void NotifyStatusPillPresentation()
    {
        OnPropertyChanged(nameof(StatusPillText));
        OnPropertyChanged(nameof(StatusPillBackgroundBrush));
        OnPropertyChanged(nameof(StatusPillBorderBrush));
        OnPropertyChanged(nameof(StatusPillForegroundBrush));
    }

    private void RefreshThemeDependentPresentation()
    {
        OnPropertyChanged(nameof(RecordingButtonBrush));
        NotifyStatusPillPresentation();
        OnPropertyChanged(nameof(AiReadinessBackgroundBrush));
        OnPropertyChanged(nameof(AiReadinessBorderBrush));
        OnPropertyChanged(nameof(AiReadinessForegroundBrush));
    }

    private void RefreshAiSettingsDependentState()
    {
        OnPropertyChanged(nameof(HasApiKeyForSelectedProvider));
        OnPropertyChanged(nameof(TranscribeButtonText));
        OnPropertyChanged(nameof(ApiKeyStatus));
        OnPropertyChanged(nameof(AiSettingsTitle));
        OnPropertyChanged(nameof(AiSettingsHelpText));
        OnPropertyChanged(nameof(AiReadinessText));
        OnPropertyChanged(nameof(AiReadinessBackgroundBrush));
        OnPropertyChanged(nameof(AiReadinessBorderBrush));
        OnPropertyChanged(nameof(AiReadinessForegroundBrush));
        OnPropertyChanged(nameof(SelectedRecordingActionHint));
        OnPropertyChanged(nameof(TranscribeHelpText));
        OnPropertyChanged(nameof(CanSummarize));
    }

    private void RefreshQueueActionState()
    {
        OnPropertyChanged(nameof(HasPendingJobForSelectedRecording));
        OnPropertyChanged(nameof(TranscribeButtonText));
        OnPropertyChanged(nameof(CanMutateSelectedRecording));
        OnPropertyChanged(nameof(CanChangeLibraryFolder));
        OnPropertyChanged(nameof(CanRename));
        OnPropertyChanged(nameof(CanTranscribe));
        OnPropertyChanged(nameof(CanSummarize));
        OnPropertyChanged(nameof(CanExportTranscript));
        OnPropertyChanged(nameof(CanSaveTranscript));
    }

    private void RefreshDerivedState()
    {
        Playback.ActionsEnabled = CanUseSelectedRecordingActions;
        OnPropertyChanged(nameof(RecordingButtonText));
        OnPropertyChanged(nameof(PauseButtonText));
        OnPropertyChanged(nameof(RecordingButtonBrush));
        NotifyStatusPillPresentation();
        OnPropertyChanged(nameof(SelectedRecordingTitle));
        OnPropertyChanged(nameof(SelectedRecordingPath));
        OnPropertyChanged(nameof(SelectedRecordingMeta));
        OnPropertyChanged(nameof(SelectedRecordingStatusText));
        OnPropertyChanged(nameof(SelectedRecordingActionHint));
        OnPropertyChanged(nameof(SourceHintText));
        OnPropertyChanged(nameof(TranscribeButtonText));
        OnPropertyChanged(nameof(ApiKeyStatus));
        OnPropertyChanged(nameof(AiSettingsTitle));
        OnPropertyChanged(nameof(AiSettingsHelpText));
        OnPropertyChanged(nameof(FolderPath));
        OnPropertyChanged(nameof(FolderReadinessText));
        OnPropertyChanged(nameof(AiReadinessText));
        OnPropertyChanged(nameof(AiReadinessBackgroundBrush));
        OnPropertyChanged(nameof(AiReadinessBorderBrush));
        OnPropertyChanged(nameof(AiReadinessForegroundBrush));
        OnPropertyChanged(nameof(PrivacyBoundaryText));
        OnPropertyChanged(nameof(DeviceStatusText));
        OnPropertyChanged(nameof(PlaybackPositionText));
        OnPropertyChanged(nameof(TrimRangeText));
        OnPropertyChanged(nameof(HasActiveTrim));
        OnPropertyChanged(nameof(TranscribeHelpText));
        OnPropertyChanged(nameof(UploadEstimateText));
        OnPropertyChanged(nameof(ExportDestinationText));
        OnPropertyChanged(nameof(HasLastExport));
        OnPropertyChanged(nameof(CanOpenLastExport));
        OnPropertyChanged(nameof(LastExportFileText));
        OnPropertyChanged(nameof(SelectedRecordingDurationSeconds));
        OnPropertyChanged(nameof(HasApiKeyForSelectedProvider));
        OnPropertyChanged(nameof(HasRecordings));
        OnPropertyChanged(nameof(HasSelectedRecording));
        OnPropertyChanged(nameof(HasTranscriptText));
        OnPropertyChanged(nameof(HasSummaryText));
        OnPropertyChanged(nameof(HasTranscriptSegments));
        OnPropertyChanged(nameof(TranscriptSaveStatusText));
        OnPropertyChanged(nameof(HasQueueJobs));
        OnPropertyChanged(nameof(HasFailedJobs));
        OnPropertyChanged(nameof(HasPendingJobs));
        OnPropertyChanged(nameof(HasCancelableJob));
        OnPropertyChanged(nameof(HasPendingRecoveries));
        OnPropertyChanged(nameof(ShowQueueBanner));
        OnPropertyChanged(nameof(IsLibraryAvailable));
        OnPropertyChanged(nameof(IsLibraryInitializing));
        OnPropertyChanged(nameof(LibraryUnavailableMessage));
        OnPropertyChanged(nameof(HasLibraryUnavailableError));
        OnPropertyChanged(nameof(CanRetryLibrary));
        OnPropertyChanged(nameof(CanSelectRecordings));
        OnPropertyChanged(nameof(CanUseSelectedRecordingActions));
        OnPropertyChanged(nameof(HasPendingJobForSelectedRecording));
        OnPropertyChanged(nameof(CanMutateSelectedRecording));
        OnPropertyChanged(nameof(CanChangeLibraryFolder));
        OnPropertyChanged(nameof(CanPauseRecording));
        OnPropertyChanged(nameof(CanRename));
        OnPropertyChanged(nameof(CanPlaySelected));
        OnPropertyChanged(nameof(CanTranscribe));
        OnPropertyChanged(nameof(CanSummarize));
        OnPropertyChanged(nameof(CanCopyTranscript));
        OnPropertyChanged(nameof(CanCopySummary));
        OnPropertyChanged(nameof(CanCopyTranscriptAndSummary));
        OnPropertyChanged(nameof(CanExportTranscript));
        OnPropertyChanged(nameof(CanSaveTranscript));
    }

    public async Task ShutdownAsync()
    {
        if (disposed || shuttingDown)
        {
            return;
        }

        FlushTranscriptEdits();
        shuttingDown = true;

        // Closing an active recorder is the highest-priority shutdown action.
        // Do not cancel the view-model lifetime until WAV closure and manifest
        // finalization have had their deliberately non-cancellable completion.
        await recordingLifecycleGate.WaitAsync();
        try
        {
            if (IsRecording)
            {
                await StopRecordingSessionAsync();
            }
        }
        finally
        {
            recordingLifecycleGate.Release();
        }

        lifetimeCancellation.Cancel();

        await initializationGate.WaitAsync();
        initializationGate.Release();

        if (busyCompletion?.Task is { } busyTask)
        {
            _ = await Task.WhenAny(busyTask, Task.Delay(TimeSpan.FromSeconds(15)));
        }

        _ = await ShutdownQueueWithTimeoutAsync(Queue);

        DisposeCore();
    }

    private static async Task<string?> ShutdownQueueWithTimeoutAsync(QueueViewModel queue)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await queue.ShutdownAsync(timeout.Token);
            return null;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            // Running jobs have already been durably requeued by the queue. A
            // non-interruptible Windows codec can unwind after this returns.
            return null;
        }
        catch (Exception ex)
        {
            // Shutdown has made the old queue unavailable even if its worker or
            // final persistence reported an error. Let a preflighted replacement
            // take over instead of retaining a disposed/stopping service.
            return ex.Message;
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        FlushTranscriptEdits();
        shuttingDown = true;
        lifetimeCancellation.Cancel();
        DisposeCore();
    }

    private void DisposeCore()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        transcriptAutosaveTimer.Stop();
        transcriptAutosaveTimer.Tick -= OnTranscriptAutosaveTick;
        TranscriptSegments.CollectionChanged -= OnTranscriptSegmentsCollectionChanged;
        Interlocked.Increment(ref sidecarLoadVersion);
        var activeSidecarLoad = Interlocked.Exchange(ref sidecarLoadCancellation, null);
        activeSidecarLoad?.Cancel();
        activeSidecarLoad?.Dispose();
        sidecarLoadTask = Task.CompletedTask;
        Settings.PropertyChanged -= OnSettingsPropertyChanged;
        Settings.RecordingsFolderChangeRequested -= OnRecordingsFolderChangeRequested;
        DetachLibraryViewModel(Library);
        Library.Dispose();
        Recording.PropertyChanged -= OnRecordingStateChanged;
        Recording.Dispose();
        Playback.PropertyChanged -= OnPlaybackPropertyChanged;
        Playback.NotificationRaised -= OnPlaybackNotificationRaised;
        Playback.PlaybackSpeedPreferenceChanged -= OnPlaybackSpeedPreferenceChanged;
        Playback.Dispose();
        recorder.CaptureFaulted -= OnCaptureFaulted;
        Queue.PropertyChanged -= OnQueuePropertyChanged;
        Queue.StateApplied -= OnQueueStateApplied;
        try
        {
            Queue.Dispose();
        }
        catch
        {
            // Remaining Running jobs are reconciled on the next startup.
        }
        lifetimeCancellation.Dispose();
        if (recorder is IDisposable disposableRecorder)
        {
            disposableRecorder.Dispose();
        }
    }

    private static string ReadTextIfExists(string path)
    {
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }

    private sealed record SelectedSidecars(
        string Transcript,
        string Summary,
        IReadOnlyList<TranscriptSegment> Segments);

    private static void CleanupStaleTranscriptionFiles()
    {
        try
        {
            var cutoff = DateTime.UtcNow - TimeSpan.FromDays(1);
            foreach (var pattern in new[] { "wsr-trim-*", "wsr-upload-*" })
            {
                foreach (var path in Directory.EnumerateFiles(Path.GetTempPath(), pattern, SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(path) < cutoff)
                        {
                            File.Delete(path);
                        }
                    }
                    catch
                    {
                        // Another WSR instance/process may still own the file.
                    }
                }
            }
        }
        catch
        {
            // Temp cleanup is opportunistic and must never block startup.
        }
    }

    private static string? GetExistingRecordingFolder(RecordingItem recording)
    {
        var folder = Path.GetDirectoryName(recording.AudioPath);
        return string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) ? null : folder;
    }

    private void CopyToClipboard(string value, string successMessage, string emptyMessage)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            StatusMessage = emptyMessage;
            return;
        }

        try
        {
            System.Windows.Clipboard.SetText(value);
            StatusMessage = successMessage;
        }
        catch (Exception ex)
        {
            StatusMessage = F("CouldNotCopy", ex.Message);
        }
    }

    private string ResolveConfiguredFolder(string configuredFolder)
    {
        try
        {
            return Path.GetFullPath(configuredFolder);
        }
        catch (Exception exception) when (
            exception is ArgumentException or
            NotSupportedException or
            PathTooLongException)
        {
            configuredFolderInitializationError = exception;
            var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var safeRoot = string.IsNullOrWhiteSpace(localData) ? Path.GetTempPath() : localData;
            return Path.Combine(safeRoot, "WSR Windows Sound Recorder", ".unavailable-library");
        }
    }

    private static async Task ValidateRecordingFolderAsync(
        string folderPath,
        CancellationToken cancellationToken)
    {
        var validation = Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(folderPath);

            // Force both directory enumeration and a real durable write. Merely
            // creating a FileSystemWatcher does not prove that final WAV and
            // queue state can be published to an offline/read-only location.
            using (var entries = Directory.EnumerateFileSystemEntries(
                       folderPath,
                       "*",
                       SearchOption.TopDirectoryOnly).GetEnumerator())
            {
                _ = entries.MoveNext();
            }

            var probePath = Path.Combine(folderPath, $".wsr-write-probe-{Guid.NewGuid():N}.tmp");
            try
            {
                using var stream = new FileStream(
                    probePath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.WriteThrough);
                stream.WriteByte(0x57);
                stream.Flush(flushToDisk: true);
            }
            finally
            {
                try
                {
                    File.Delete(probePath);
                }
                catch (FileNotFoundException)
                {
                }
            }
        }, cancellationToken);

        try
        {
            await validation.WaitAsync(TimeSpan.FromSeconds(8), cancellationToken);
        }
        catch (TimeoutException exception)
        {
            throw new IOException(
                "The recordings folder did not respond within 8 seconds.",
                exception);
        }
    }

    private void SetLibraryAvailable()
    {
        LibraryUnavailableMessage = "";
        IsLibraryAvailable = true;
    }

    private void SetLibraryUnavailable(Exception exception)
    {
        if (disposed)
        {
            return;
        }

        try
        {
            Library.StopWatching();
        }
        catch (ObjectDisposedException)
        {
        }

        IsLibraryAvailable = false;
        queueStorageInitialized = false;
        var configuredPath = configuredFolderInitializationError is null
            ? library.FolderPath
            : Settings.RecordingsFolderPath;
        LibraryUnavailableMessage = F(
            "RecordingsFolderUnavailable",
            configuredPath,
            ExceptionMessage(exception));
        ShowError(LibraryUnavailableMessage);
    }

    private void ObserveBackgroundTask(
        Task task,
        string operation,
        bool markLibraryUnavailableOnStorageFailure = false)
    {
        ArgumentNullException.ThrowIfNull(task);
        _ = ObserveBackgroundTaskCoreAsync(
            task,
            operation,
            markLibraryUnavailableOnStorageFailure);
    }

    private async Task ObserveBackgroundTaskCoreAsync(
        Task task,
        string operation,
        bool markLibraryUnavailableOnStorageFailure)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException) when (
            shuttingDown || lifetimeCancellation.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (shuttingDown || disposed)
        {
        }
        catch (Exception exception)
        {
            ReportOperationFailure(
                operation,
                exception,
                markLibraryUnavailableOnStorageFailure);
        }
    }

    private void ReportOperationFailure(
        string operation,
        Exception exception,
        bool markLibraryUnavailableOnStorageFailure = false)
    {
        if (disposed || shuttingDown)
        {
            return;
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            {
                dispatcher.BeginInvoke(new Action(() => ReportOperationFailure(
                    operation,
                    exception,
                    markLibraryUnavailableOnStorageFailure)));
            }

            return;
        }

        if (markLibraryUnavailableOnStorageFailure && IsStorageFailure(exception))
        {
            SetLibraryUnavailable(exception);
            return;
        }

        ShowError(F("ContextWithError", operation, ExceptionMessage(exception)));
    }

    private static bool IsStorageFailure(Exception exception)
    {
        if (exception is AggregateException aggregate)
        {
            return aggregate.Flatten().InnerExceptions.Any(IsStorageFailure);
        }

        return exception is IOException or
            UnauthorizedAccessException or
            ArgumentException or
            NotSupportedException;
    }

    private static string ExceptionMessage(Exception exception)
    {
        if (exception is AggregateException aggregate)
        {
            return string.Join(
                " ",
                aggregate.Flatten().InnerExceptions
                    .Select(item => item.Message)
                    .Where(message => !string.IsNullOrWhiteSpace(message))
                    .Distinct(StringComparer.Ordinal));
        }

        return string.IsNullOrWhiteSpace(exception.Message)
            ? exception.GetType().Name
            : exception.Message;
    }

    private void ShowError(string message)
    {
        if (disposed)
        {
            return;
        }

        StatusMessage = message;
        ErrorBannerText = message;
        errorBannerTimer.Stop();
        errorBannerTimer.Start();
    }

    [RelayCommand]
    private void DismissError()
    {
        errorBannerTimer.Stop();
        ErrorBannerText = "";
    }

    private static string ApiKeyEnvironmentVariable(AIProvider provider) => provider switch
    {
        AIProvider.ElevenLabs => "ELEVENLABS_API_KEY",
        AIProvider.OpenAI => "OPENAI_API_KEY",
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null)
    };

    private static bool HasApiKey(AIProvider provider) =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ApiKeyEnvironmentVariable(provider)));

    private static System.Windows.Media.Brush ThemeBrush(string key)
    {
        if (ThemeService.Resource(key) is System.Windows.Media.Brush brush)
        {
            return brush;
        }

        var fallback = new SolidColorBrush(System.Windows.Media.Color.FromRgb(100, 116, 139));
        fallback.Freeze();
        return fallback;
    }

    private static string FormatTranscriptionRange(RecordingItem recording, TranscriptionJob job)
    {
        var start = Math.Clamp(job.TrimStartSeconds ?? 0, 0, recording.DurationSeconds);
        var end = Math.Clamp(job.TrimEndSeconds ?? recording.DurationSeconds, start, recording.DurationSeconds);
        if (start <= 0 && end >= recording.DurationSeconds - 0.1)
        {
            return L("FullRecording");
        }

        return $"{FormatDuration(TimeSpan.FromSeconds(start))}-{FormatDuration(TimeSpan.FromSeconds(end))}";
    }

    private static string FormatDuration(TimeSpan duration)
    {
        return duration.TotalHours >= 1
            ? duration.ToString(@"hh\:mm\:ss")
            : duration.ToString(@"mm\:ss");
    }

    private static string FormatByteSize(long bytes)
    {
        var value = Math.Max(0, bytes);
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var size = (double)value;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        return unit == 0 ? $"{value} {units[unit]}" : $"{size:0.#} {units[unit]}";
    }

    private static string FormatInsufficientRecordingSpace(
        InsufficientRecordingSpaceException exception) =>
        F(
            "InsufficientRecordingSpace",
            FormatByteSize(exception.AvailableBytes),
            FormatByteSize(exception.RequiredBytes));

    private static string UserFacingRecordingError(Exception exception)
    {
        var current = exception;
        while (current is RecordingSessionOperationException { InnerException: not null } operation)
        {
            current = operation.InnerException;
        }

        return current is InsufficientRecordingSpaceException insufficient
            ? FormatInsufficientRecordingSpace(insufficient)
            : ExceptionMessage(exception);
    }

    private static TranscriptExportLabels CurrentTranscriptExportLabels(AudioSource source) => new(
        L("Source"),
        L("Recorded"),
        L("Duration"),
        L("Transcript"),
        LocalizedDisplayNames.AudioSource(source));

    private static string L(string key) => LocalizationService.Current.Get(key);

    private static string F(string key, params object?[] arguments) =>
        LocalizationService.Current.Format(key, arguments);

}
