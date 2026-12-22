using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.AI;
using WSR.Services.Audio;
using WSR.Services.Backup;
using WSR.Services.Calendar;
using WSR.Services.Integrations;
using WSR.Services.Library;
using WSR.Services.Recording;
using WSR.Services.Updates;
using WSR.Windows.Services;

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
    private readonly IAudioDeviceMonitor? deviceMonitor;
    private readonly ISecretProvider? secretProvider;
    private readonly DispatcherTimer errorBannerTimer;
    private readonly DispatcherTimer transcriptAutosaveTimer;
    private readonly SemaphoreSlim recordingLifecycleGate = new(1, 1);
    private readonly SemaphoreSlim initializationGate = new(1, 1);
    private readonly CancellationTokenSource lifetimeCancellation = new();
    private readonly List<RecordingBookmark> pendingRecordingBookmarks = [];
    private readonly SilenceAutoPauseTracker silenceAutoPauseTracker = new();
    private readonly IcsCalendarService calendarService;
    private readonly GitHubReleaseUpdateService updateService;
    private readonly SummaryWebhookService summaryWebhookService;
    private const string SummaryWebhookSecretName = "summary-webhook-secret";
    private Guid? lastFailedTranscriptionRecordingId;
    private Guid? pendingAttachNoteId;
    private MeetingAutoDetectService? meetingAutoDetectService;
    private LiveCaptionsService? liveCaptionsService;
    private int silenceAutoPauseInFlight;
    private CancellationTokenSource? sidecarLoadCancellation;
    private CancellationTokenSource? summarizeCancellation;
    private CancellationTokenSource? cloudBackupCancellation;
    private CancellationTokenSource? whisperDownloadCancellation;
    private const string R2AccessKeySecretName = "cloudflare-r2-access-key-id";
    private const string R2SecretKeySecretName = "cloudflare-r2-secret-access-key";
    private const string R2PassphraseSecretName = "cloudflare-r2-encryption-passphrase";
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
    private ObservableCollection<RecordingBookmark> selectedRecordingBookmarks = [];

    [ObservableProperty]
    private ObservableCollection<RecordingChapter> selectedRecordingChapters = [];

    [ObservableProperty]
    private bool isGeneratingChapters;

    [ObservableProperty]
    private string liveCaptionText = "";

    [ObservableProperty]
    private string detectedMeetingPromptText = "";

    [ObservableProperty]
    private bool isSelectedRecordingFavorite;

    [ObservableProperty]
    private TranscriptSegment? activeTranscriptSegment;

    [ObservableProperty]
    private bool showRawSummaryMarkdown;

    [ObservableProperty]
    private AudioSelfTestReport? lastAudioSelfTestReport;

    [ObservableProperty]
    private string audioSelfTestStatusText = "";

    [ObservableProperty]
    private bool isCloudBackupBusy;

    [ObservableProperty]
    private string cloudBackupStatusText = "";

    [ObservableProperty]
    private bool hasCloudflareR2Credentials;

    [ObservableProperty]
    private string cloudflareR2CredentialStatusText = "";

    [ObservableProperty]
    private bool isDownloadingWhisperModel;

    [ObservableProperty]
    private double whisperDownloadProgressPercent;

    [ObservableProperty]
    private string whisperModelStatusText = "";

    [ObservableProperty]
    private bool isSelectedWhisperModelInstalled;

    [ObservableProperty]
    private string apiKeyTestStatusText = "";

    [ObservableProperty]
    private bool isTestingApiKey;

    [ObservableProperty]
    private string additionalSummaryInstruction = "";

    [ObservableProperty]
    private bool hasFailedTranscriptionRecovery;

    [ObservableProperty]
    private bool isSuggestingTitle;

    [ObservableProperty]
    private string calendarStatusText = "";

    [ObservableProperty]
    private string activeCalendarEventText = "";

    [ObservableProperty]
    private bool isUpdateAvailable;

    [ObservableProperty]
    private string updateStatusText = "";

    [ObservableProperty]
    private string latestUpdateVersion = "";

    [ObservableProperty]
    private string latestUpdateUrl = "";

    [ObservableProperty]
    private string latestUpdateNotes = "";

    [ObservableProperty]
    private bool isCheckingUpdates;

    [ObservableProperty]
    private string liveScratchpadText = "";

    [ObservableProperty]
    private string selectedRecordingNotes = "";

    [ObservableProperty]
    private string webhookStatusText = "";

    [ObservableProperty]
    private bool isWebhookBusy;

    [ObservableProperty]
    private bool isSelectedRecordingPinned;

    [ObservableProperty]
    private bool isZenFocusMode;

    [ObservableProperty]
    private bool isNoteSplitViewEnabled = true;

    [ObservableProperty]
    private bool autoTimestampNotes = true;

    [ObservableProperty]
    private bool isTransformingNote;

    [ObservableProperty]
    private bool isVaultSyncBusy;

    [ObservableProperty]
    private string vaultSyncStatusText = "";

    [ObservableProperty]
    private ObservableCollection<NoteTimestampAnchor> selectedNoteTimestampAnchors = [];

    [ObservableProperty]
    private ObservableCollection<NoteCheckboxItem> selectedNoteCheckboxes = [];

    [ObservableProperty]
    private ObservableCollection<LinkedNoteRef> selectedOutgoingLinks = [];

    [ObservableProperty]
    private ObservableCollection<LinkedNoteRef> selectedBacklinks = [];

    [ObservableProperty]
    private PreviousMeetingContext? previousMeetingContext;

    public event EventHandler? OpenNotesTabRequested;
    public event EventHandler<RecordingItem>? MoveFolderRequested;

    [ObservableProperty]
    private TranscriptExportFormat selectedExportFormat = TranscriptExportFormat.Markdown;

    [ObservableProperty]
    private string statusMessage = LocalizationService.Current.Get("StatusReady");

    [ObservableProperty]
    private bool isBusy;

    [ObservableProperty]
    private bool isSummarizing;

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
        IApiCredentialStore credentialStore,
        IAudioDeviceMonitor? deviceMonitor = null,
        ISecretProvider? secretProvider = null,
        IAudioPlaybackEngine? playbackEngine = null)
    {
        this.recorder = recorder;
        this.aiService = aiService;
        this.deviceMonitor = deviceMonitor;
        this.secretProvider = secretProvider;
        Settings = new SettingsViewModel(
            settingsStore,
            credentialStore,
            new ProcessApiKeyEnvironment(secretProvider),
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
        AttachRecordingViewModel(Recording);
        recoveryService = new RecordingRecoveryService(library, sessionStore);
        jobStore = new TranscriptionJobStore(folder);
        Queue = CreateQueueViewModel(CreateQueueService(reconcileInterruptedJobs: false));
        Playback = new PlaybackViewModel(Settings.PlaybackSpeed, playbackEngine: playbackEngine);
        Playback.EnableSmartSpeedSkipSilence = Settings.EnableSmartSpeedSkipSilence;
        Playback.EnableLoudnessNormalization = Settings.EnablePlaybackLoudnessNormalization;
        Playback.EnableVoiceClarity = Settings.EnablePlaybackVoiceClarity;
        calendarService = new IcsCalendarService(isLocalOnlyMode: () => Settings.LocalOnlyMode);
        updateService = new GitHubReleaseUpdateService(isLocalOnlyMode: () => Settings.LocalOnlyMode);
        summaryWebhookService = new SummaryWebhookService(isLocalOnlyMode: () => Settings.LocalOnlyMode);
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
        if (this.deviceMonitor is not null)
        {
            this.deviceMonitor.DeviceTopologyChanged += OnAudioDeviceTopologyChanged;
        }
        errorBannerTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        errorBannerTimer.Tick += (_, _) =>
        {
            errorBannerTimer.Stop();
            ErrorBannerText = "";
        };

        RefreshCloudflareR2CredentialState();
        RefreshWhisperModelState();
    }

    public bool CanRunCloudBackupActions => !IsCloudBackupBusy;
    public bool CanDownloadWhisperModel => !IsDownloadingWhisperModel;

    partial void OnIsCloudBackupBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanRunCloudBackupActions));
    }

    partial void OnIsDownloadingWhisperModelChanged(bool value)
    {
        OnPropertyChanged(nameof(CanDownloadWhisperModel));
    }

    public IReadOnlyList<TranscriptExportFormat> ExportFormats { get; }
    public IReadOnlyList<WhisperModelDescriptor> AvailableWhisperModels { get; } = WhisperModelManager.Catalog;
    public Func<CloudflareR2Configuration, string, CloudflareR2BackupService>? CloudBackupServiceFactory { get; set; }
    public WhisperModelManager WhisperModels { get; set; } = new();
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
            StartMeetingAutoDetect();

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
    public string PrivacyBoundaryText => Settings.LocalOnlyMode
        ? "Local-Only / Air-Gap Mode active (cloud network blocked)"
        : L("LocalUntilTranscribe");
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
            if (SelectedRecording is null || SelectedRecording.IsNoteOnly)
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
    public bool CanSummarize => CanMutateSelectedRecording &&
        !IsSummarizing &&
        !string.IsNullOrWhiteSpace(TranscriptText) &&
        HasSummaryProviderReady;
    public bool HasSummaryProviderReady => Settings.SelectedTextProvider == TextAIProvider.OpenAICompatible
        ? !string.IsNullOrWhiteSpace(Settings.CustomLlmEndpoint) && !string.IsNullOrWhiteSpace(Settings.CustomLlmModel)
        : Settings.HasApiKey(AIProvider.OpenAI);
    public bool HasSelectedRecordingBookmarks => SelectedRecordingBookmarks.Count > 0;
    public bool HasSelectedRecordingChapters => SelectedRecordingChapters.Count > 0;
    public bool HasLiveCaption => !string.IsNullOrWhiteSpace(LiveCaptionText);
    public bool HasMeetingDetectedPrompt => !string.IsNullOrWhiteSpace(DetectedMeetingPromptText);
    public bool IsSelectedRecordingOffloaded => SelectedRecording?.IsAudioOffloaded == true;
    public bool CanOffloadSelectedRecordingAudio =>
        CanMutateSelectedRecording &&
        SelectedRecording is { HasLocalAudio: true, IsAudioOffloaded: false } &&
        HasCloudflareR2Credentials &&
        !Settings.LocalOnlyMode &&
        !IsCloudBackupBusy;
    public bool CanGenerateChapters => CanMutateSelectedRecording && !IsGeneratingChapters && HasTranscriptText;
    public string HeaderModePillText => Settings.LocalOnlyMode
        ? "Air-Gap"
        : Settings.CloudflareR2BackupEnabled && HasCloudflareR2Credentials
            ? "R2 Cloud"
            : Settings.SelectedProvider == AIProvider.LocalWhisper
                ? "Local Whisper"
                : Settings.SelectedProvider.ToDisplayName();
    public bool CanExportToObsidian => CanUseSelectedRecordingActions && HasTranscriptText;

    partial void OnLiveCaptionTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasLiveCaption));
    }

    partial void OnDetectedMeetingPromptTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasMeetingDetectedPrompt));
    }

    partial void OnIsGeneratingChaptersChanged(bool value)
    {
        OnPropertyChanged(nameof(CanGenerateChapters));
    }
    public string SummaryViewToggleLabel => ShowRawSummaryMarkdown ? "Rendered preview" : "Raw markdown";
    public string FavoriteToggleLabel => IsSelectedRecordingFavorite ? "Remove from favorites" : "Add to favorites";
    public string PinToggleLabel => IsSelectedRecordingPinned ? "Unpin from top" : "Pin to top";
    public string ZenFocusToggleLabel => IsZenFocusMode ? "Exit Zen (F11)" : "Zen Mode";
    public string NoteSplitToggleLabel => IsNoteSplitViewEnabled ? "Stacked view" : "Split view";
    public bool SelectedRecordingIsNoteOnly => SelectedRecording?.IsNoteOnly == true;
    public bool CanRecordIntoSelectedNote => CanUseSelectedRecordingActions && SelectedRecording?.IsNoteOnly == true;
    public bool HasSelectedNoteTimestampAnchors => SelectedNoteTimestampAnchors.Count > 0;
    public bool HasSelectedNoteCheckboxes => SelectedNoteCheckboxes.Count > 0;
    public bool HasSelectedOutgoingLinks => SelectedOutgoingLinks.Count > 0;
    public bool HasSelectedBacklinks => SelectedBacklinks.Count > 0;
    public bool HasAnyLinkedNotes => HasSelectedOutgoingLinks || HasSelectedBacklinks;
    public bool HasPreviousMeetingContext => PreviousMeetingContext is not null;
    public string PreviousMeetingBannerText
    {
        get
        {
            var ctx = PreviousMeetingContext;
            if (ctx is null)
            {
                return "";
            }

            var datePart = ctx.PreviousStartedAt.ToLocalTime().ToString("dd MMM yyyy");
            var tasksPart = ctx.OpenActionItems.Count > 0
                ? $" · {ctx.OpenActionItems.Count} open action item(s): {ctx.OpenActionItems[0]}"
                : " · Click to review previous notes";
            return $"Last time ({datePart}): {ctx.PreviousTitle}{tasksPart}";
        }
    }
    public bool CanTransformSelectedNote =>
        HasSelectedRecording &&
        !IsTransformingNote &&
        HasSummaryProviderReady &&
        (!string.IsNullOrWhiteSpace(SelectedRecordingNotes) || !string.IsNullOrWhiteSpace(TranscriptText));
    public string ThemeToggleGlyph => ThemeService.IsDarkTheme ? "\uE706" : "\uE708";

    [RelayCommand]
    private void ToggleQuickTheme()
    {
        Settings.SelectedTheme = ThemeService.IsDarkTheme
            ? AppThemePreference.Light
            : AppThemePreference.Dark;
        OnPropertyChanged(nameof(ThemeToggleGlyph));
    }

    [RelayCommand]
    private void ClearLibrarySearch()
    {
        Library.SearchText = "";
    }

    [RelayCommand]
    private void SkipPlaybackBackward()
    {
        SeekRelative(-10);
    }

    [RelayCommand]
    private void SkipPlaybackForward()
    {
        SeekRelative(10);
    }

    public void SeekRelative(double deltaSeconds)
    {
        if (!Playback.CanSeek)
        {
            return;
        }

        Playback.PlaybackPositionSeconds = Math.Clamp(
            Playback.PlaybackPositionSeconds + deltaSeconds,
            0,
            Playback.SelectedRecordingDurationSeconds);
    }

    partial void OnShowRawSummaryMarkdownChanged(bool value)
    {
        OnPropertyChanged(nameof(SummaryViewToggleLabel));
    }

    partial void OnIsSelectedRecordingFavoriteChanged(bool value)
    {
        OnPropertyChanged(nameof(FavoriteToggleLabel));
    }

    partial void OnIsSelectedRecordingPinnedChanged(bool value)
    {
        OnPropertyChanged(nameof(PinToggleLabel));
    }

    partial void OnIsZenFocusModeChanged(bool value)
    {
        OnPropertyChanged(nameof(ZenFocusToggleLabel));
    }

    partial void OnIsNoteSplitViewEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(NoteSplitToggleLabel));
    }

    partial void OnIsTransformingNoteChanged(bool value)
    {
        OnPropertyChanged(nameof(CanTransformSelectedNote));
    }

    partial void OnSelectedRecordingNotesChanged(string value)
    {
        RefreshNoteDerivedMetadata(SelectedRecording);
        OnPropertyChanged(nameof(CanTransformSelectedNote));
    }

    partial void OnPreviousMeetingContextChanged(PreviousMeetingContext? value)
    {
        OnPropertyChanged(nameof(HasPreviousMeetingContext));
        OnPropertyChanged(nameof(PreviousMeetingBannerText));
    }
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
        RefreshNoteLinkIntelligence(SelectedRecording);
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
            if (!IsRecording || IsRecordingPaused)
            {
                silenceAutoPauseTracker.Reset();
            }

            RefreshDerivedState();
        }

        if (e.PropertyName is nameof(RecordingSessionViewModel.MicrophoneLevel) or
            nameof(RecordingSessionViewModel.SystemLevel))
        {
            CheckSilenceAutoPauseGuard();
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

    private void AttachRecordingViewModel(RecordingSessionViewModel viewModel)
    {
        viewModel.PropertyChanged += OnRecordingStateChanged;
        viewModel.LowDiskSpaceWarning += OnRecordingLowDiskSpaceWarning;
        viewModel.AutoPaused += OnRecordingAutoPaused;
        viewModel.SegmentRotated += OnRecordingSegmentRotated;
    }

    private void DetachRecordingViewModel(RecordingSessionViewModel viewModel)
    {
        viewModel.PropertyChanged -= OnRecordingStateChanged;
        viewModel.LowDiskSpaceWarning -= OnRecordingLowDiskSpaceWarning;
        viewModel.AutoPaused -= OnRecordingAutoPaused;
        viewModel.SegmentRotated -= OnRecordingSegmentRotated;
    }

    private void OnRecordingLowDiskSpaceWarning(long availableBytes)
    {
        var remainingMb = Math.Max(0, availableBytes / (1024 * 1024));
        ShowError($"Low disk space ({remainingMb} MB remaining). Free up space soon so recording can continue safely.");
    }

    private void OnRecordingAutoPaused(RecordingSessionSnapshot snapshot, string message)
    {
        ShowError(message);
        StatusMessage = message;
        RefreshDerivedState();
    }

    private void OnRecordingSegmentRotated(RecordingSessionSnapshot snapshot)
    {
        StatusMessage = $"Continued recording seamlessly (segment {snapshot.CompletedSegmentCount + 1}).";
        RefreshDerivedState();
    }

    private void OnAudioDeviceTopologyChanged(AudioDeviceTopologyChange change)
    {
        if (disposed || shuttingDown)
        {
            return;
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            return;
        }

        dispatcher.BeginInvoke(new Action(() => ObserveBackgroundTask(
            HandleAudioDeviceTopologyChangedAsync(change),
            "Audio device update")), DispatcherPriority.Background);
    }

    private async Task HandleAudioDeviceTopologyChangedAsync(AudioDeviceTopologyChange change)
    {
        if (disposed || shuttingDown)
        {
            return;
        }

        if (!IsRecording)
        {
            await Settings.InitializeAudioDevicesAsync(lifetimeCancellation.Token, force: true);
            return;
        }

        // Only auto-rotate when recording actively using the Windows default endpoint
        // and the relevant endpoint flow changed (e.g. Bluetooth HFP/A2DP switch).
        if (IsRecordingPaused)
        {
            return;
        }

        var usesDefaultMic = Settings.SelectedSource is AudioSource.Microphone or AudioSource.MicAndSystem &&
                             string.IsNullOrWhiteSpace(Settings.SelectedMicrophoneDevice?.Id);
        var usesDefaultSystem = Settings.SelectedSource is AudioSource.System or AudioSource.MicAndSystem &&
                                string.IsNullOrWhiteSpace(Settings.SelectedSystemDevice?.Id);
        var affectsCurrentCapture =
            (change.Flow == NAudio.CoreAudioApi.DataFlow.Capture && usesDefaultMic) ||
            (change.Flow == NAudio.CoreAudioApi.DataFlow.Render && usesDefaultSystem) ||
            change.Kind == AudioDeviceTopologyChangeKind.DeviceRemoved;

        if (!affectsCurrentCapture)
        {
            return;
        }

        await recordingLifecycleGate.WaitAsync();
        try
        {
            if (!IsRecording || IsRecordingPaused || disposed || shuttingDown)
            {
                return;
            }

            try
            {
                await Recording.RotateSegmentAsync(RecordingPauseReason.DeviceChange);
                StatusMessage = "Audio device changed; sealed previous segment and resumed recording.";
            }
            catch (Exception ex)
            {
                await PreserveFailedRecordingSessionAsync(
                    ex,
                    "Audio device changed during capture and could not be reopened cleanly",
                    "RecordingCaptureFailureOperation");
            }
        }
        finally
        {
            recordingLifecycleGate.Release();
            RefreshDerivedState();
        }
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
        RefreshSelectedRecordingBookmarks(recording);
        RefreshSelectedRecordingChapters(recording);
        SelectedRecordingNotes = recording?.Metadata.ManualNotes ?? "";
        IsSelectedRecordingFavorite = recording?.Metadata.IsFavorite == true;
        IsSelectedRecordingPinned = recording?.Metadata.IsPinned == true;
        RefreshNoteDerivedMetadata(recording);
        RefreshPreviousMeetingContext(recording);
        OnPropertyChanged(nameof(SelectedRecordingIsNoteOnly));
        OnPropertyChanged(nameof(CanRecordIntoSelectedNote));
        OnPropertyChanged(nameof(IsSelectedRecordingOffloaded));
        OnPropertyChanged(nameof(CanOffloadSelectedRecordingAudio));
        OnPropertyChanged(nameof(CanGenerateChapters));
        OnPropertyChanged(nameof(CanTransformSelectedNote));
        Playback.LoadRecording(recording);
        if (recording?.SearchMatchTimestampSeconds is { } matchTs && matchTs > 0 && recording.HasLocalAudio)
        {
            Playback.PlaybackPositionSeconds = Math.Clamp(matchTs, 0, Playback.SelectedRecordingDurationSeconds);
        }

        InvalidateExportPreview();
        RefreshDerivedState();
    }

    private void RefreshSelectedRecordingChapters(RecordingItem? recording)
    {
        var items = recording?.Metadata.Chapters?
            .OrderBy(c => c.TimestampSeconds)
            .ToList() ?? [];
        SelectedRecordingChapters = new ObservableCollection<RecordingChapter>(items);
        OnPropertyChanged(nameof(HasSelectedRecordingChapters));
    }

    private void RefreshSelectedRecordingBookmarks(RecordingItem? recording)
    {
        var items = recording?.Metadata.Bookmarks?
            .OrderBy(b => b.TimestampSeconds)
            .ToList() ?? [];
        SelectedRecordingBookmarks = new ObservableCollection<RecordingBookmark>(items);
        OnPropertyChanged(nameof(HasSelectedRecordingBookmarks));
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
                OnPropertyChanged(nameof(ThemeToggleGlyph));
                break;
            case nameof(SettingsViewModel.SelectedProvider):
            case nameof(SettingsViewModel.HasApiKeyForSelectedProvider):
                RefreshAiSettingsDependentState();
                OnPropertyChanged(nameof(HeaderModePillText));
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
            case nameof(SettingsViewModel.LocalWhisperModel):
                RefreshWhisperModelState();
                break;
            case nameof(SettingsViewModel.LocalOnlyMode):
                OnPropertyChanged(nameof(PrivacyBoundaryText));
                OnPropertyChanged(nameof(HeaderModePillText));
                OnPropertyChanged(nameof(CanOffloadSelectedRecordingAudio));
                break;
            case nameof(SettingsViewModel.CloudflareR2BackupEnabled):
                OnPropertyChanged(nameof(HeaderModePillText));
                break;
            case nameof(SettingsViewModel.EnableSmartSpeedSkipSilence):
                Playback.EnableSmartSpeedSkipSilence = Settings.EnableSmartSpeedSkipSilence;
                break;
            case nameof(SettingsViewModel.EnablePlaybackLoudnessNormalization):
                Playback.EnableLoudnessNormalization = Settings.EnablePlaybackLoudnessNormalization;
                break;
            case nameof(SettingsViewModel.EnablePlaybackVoiceClarity):
                Playback.EnableVoiceClarity = Settings.EnablePlaybackVoiceClarity;
                break;
            case nameof(SettingsViewModel.SelectedTextProvider):
            case nameof(SettingsViewModel.CustomLlmEndpoint):
            case nameof(SettingsViewModel.CustomLlmModel):
                OnPropertyChanged(nameof(HasSummaryProviderReady));
                OnPropertyChanged(nameof(CanSummarize));
                SummarizeSelectedCommand.NotifyCanExecuteChanged();
                break;
            case nameof(SettingsViewModel.CloudflareR2EncryptBackups):
                RefreshCloudflareR2CredentialState();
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
                UpdateActiveTranscriptSegment(Playback.PlaybackPositionSeconds);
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

        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = L("ChooseRecordingsFolderDescription"),
            InitialDirectory = Directory.Exists(currentFolderPath) ? currentFolderPath : null
        };

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            return;
        }

        var selectedFolderPath = dialog.FolderName;
        if (Path.GetFullPath(selectedFolderPath).Equals(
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
            await ValidateRecordingFolderAsync(selectedFolderPath, lifetimeCancellation.Token);
            var candidateLibrary = new RecordingLibrary(selectedFolderPath);
            var candidateWorkspace = new RecordingLibraryWorkspace(candidateLibrary, loadImmediately: false);
            candidateLibraryViewModel = CreateLibraryViewModel(
                candidateWorkspace,
                attachEvents: false,
                watchFileSystem: false);
            candidateLibraryViewModel.SelectedSort = Settings.RecordingSort;
            await candidateLibraryViewModel.RefreshAsync(lifetimeCancellation.Token);
            var candidateSessionStore = new RecordingSessionManifestStore(selectedFolderPath);
            candidateRecordingSession = CreateRecordingViewModel(
                candidateLibrary,
                candidateSessionStore);
            var candidateRecoveryService = new RecordingRecoveryService(
                candidateLibrary,
                candidateSessionStore);
            var candidateJobStore = new TranscriptionJobStore(selectedFolderPath);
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
            DetachRecordingViewModel(Recording);
            Recording.Dispose();
            Recording = candidateRecordingSession;
            candidateRecordingSession = null;
            AttachRecordingViewModel(Recording);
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

            Settings.CommitRecordingsFolderChange(selectedFolderPath);
            configuredFolderInitializationError = null;
            SetLibraryAvailable();
            StartMeetingAutoDetect();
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

    partial void OnIsSummarizingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSummarize));
        SummarizeSelectedCommand.NotifyCanExecuteChanged();
        CancelSummarizeCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void CancelSummarize()
    {
        var active = Interlocked.Exchange(ref summarizeCancellation, null);
        if (active is null)
        {
            return;
        }

        try
        {
            active.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    [RelayCommand]
    private async Task SummarizeSelectedAsync()
    {
        var recording = SelectedRecording;
        if (recording is null || IsBusy || IsSummarizing)
        {
            return;
        }

        var transcript = TranscriptText.Trim();
        if (string.IsNullOrWhiteSpace(transcript))
        {
            StatusMessage = L("TranscriptIsEmpty");
            return;
        }

        if (!string.IsNullOrWhiteSpace(SelectedRecordingNotes) &&
            !string.Equals(SelectedRecordingNotes.Trim(), recording.Metadata.ManualNotes?.Trim() ?? "", StringComparison.Ordinal))
        {
            SaveSelectedRecordingNotes();
            recording = SelectedRecording ?? recording;
        }

        var effectiveCustomPrompt = Settings.ResolveEffectiveCustomPrompt();
        var vocabularyContext = VocabularyPromptBuilder.BuildLlmVocabularyContext(Settings.CustomVocabulary);
        var useCustomChatProvider =
            Settings.SelectedTextProvider == TextAIProvider.OpenAICompatible ||
            Settings.SelectedSummaryTemplate != SummaryTemplateKind.General ||
            !string.IsNullOrWhiteSpace(effectiveCustomPrompt) ||
            !string.IsNullOrWhiteSpace(AdditionalSummaryInstruction) ||
            !string.IsNullOrWhiteSpace(SelectedRecordingNotes) ||
            !string.IsNullOrWhiteSpace(vocabularyContext);

        if (Settings.SelectedTextProvider == TextAIProvider.OpenAI && !Settings.HasApiKey(AIProvider.OpenAI))
        {
            ShowError(L("OpenAIKeyRequiredForSummary"));
            return;
        }

        if (Settings.SelectedTextProvider == TextAIProvider.OpenAICompatible &&
            (string.IsNullOrWhiteSpace(Settings.CustomLlmEndpoint) || string.IsNullOrWhiteSpace(Settings.CustomLlmModel)))
        {
            ShowError("Configure your OpenAI-compatible endpoint and model in Cloud & AI > AI & Privacy.");
            return;
        }

        if (!FlushTranscriptEdits())
        {
            return;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCancellation.Token);
        var previous = Interlocked.Exchange(ref summarizeCancellation, cts);
        previous?.Cancel();
        previous?.Dispose();

        IsSummarizing = true;
        StatusMessage = L("StatusSummarizing");
        try
        {
            string summaryMarkdown;
            if (useCustomChatProvider)
            {
                using var handler = new LocalOnlyHttpMessageHandler(() => Settings.LocalOnlyMode);
                using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };
                var chat = new OpenAICompatibleChatProvider(client);
                var endpoint = Settings.SelectedTextProvider == TextAIProvider.OpenAICompatible
                    ? Settings.CustomLlmEndpoint
                    : "https://api.openai.com/v1";
                var model = Settings.SelectedTextProvider == TextAIProvider.OpenAICompatible
                    ? Settings.CustomLlmModel
                    : Environment.GetEnvironmentVariable("OPENAI_SUMMARY_MODEL") ?? "gpt-4.1-mini";
                var apiKey = Settings.HasApiKey(AIProvider.OpenAI)
                    ? new ProcessApiKeyEnvironment(secretProvider).ReadApiKey(AIProvider.OpenAI)
                    : null;
                summaryMarkdown = await chat.SummarizeAsync(
                    transcript,
                    endpoint,
                    model,
                    apiKey,
                    Settings.SelectedSummaryTemplate,
                    effectiveCustomPrompt,
                    cts.Token,
                    AdditionalSummaryInstruction,
                    SelectedRecordingNotes,
                    vocabularyContext);
            }
            else
            {
                // ProviderAIService enforces a 5-minute timeout per chunk, so long
                // map-reduce transcripts complete without a premature outer timeout.
                var response = await aiService.SummarizeAsync(transcript, cts.Token);
                summaryMarkdown = response.Markdown;
            }

            if (string.IsNullOrWhiteSpace(summaryMarkdown))
            {
                throw new InvalidOperationException(
                    L("ProviderReturnedEmptySummary"));
            }

            library.WriteSummary(summaryMarkdown, recording);
            if (SelectedRecording?.Id == recording.Id)
            {
                SummaryText = summaryMarkdown;
            }
            StatusMessage = L("SummaryReady");

            if (Settings.AutoSendSummaryWebhook && !string.IsNullOrWhiteSpace(Settings.SummaryWebhookUrl))
            {
                ObserveBackgroundTask(
                    DeliverSummaryWebhookAsync(recording, summaryMarkdown),
                    "summary webhook delivery");
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (!shuttingDown && !disposed)
            {
                StatusMessage = L("StatusReady");
            }
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref summarizeCancellation, null, cts), cts))
            {
                cts.Dispose();
            }

            IsSummarizing = false;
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
            pendingRecordingBookmarks.Clear();
            silenceAutoPauseTracker.Reset();
            DetectedMeetingPromptText = "";
            LiveCaptionText = "";
            if (!pendingAttachNoteId.HasValue)
            {
                LiveScratchpadText = "";
            }
            _ = await Recording.StartAsync(
                Settings.SelectedSource,
                CurrentCaptureOptions(),
                lifetimeCancellation.Token);
            StartLiveCaptionsIfEnabled();
            ShowSleepResumePrompt = false;
            StatusMessage = F("RecordingSourceActive", LocalizedDisplayNames.AudioSource(Settings.SelectedSource));
        }
        catch (InsufficientRecordingSpaceException exception)
        {
            pendingAttachNoteId = null;
            ShowError(FormatInsufficientRecordingSpace(exception));
            RefreshDerivedState();
        }
        catch (Exception ex)
        {
            pendingAttachNoteId = null;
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
            StopLiveCaptions();
            silenceAutoPauseTracker.Reset();
            var savedRecording = result.Recording;

            var metadataModified = false;
            if (Settings.EnableDualChannelRecording && savedRecording.Source == AudioSource.MicAndSystem)
            {
                savedRecording.Metadata.ChannelLayout = RecordingChannelLayout.DualMeRemote;
                metadataModified = true;
            }

            if (pendingRecordingBookmarks.Count > 0)
            {
                savedRecording.Metadata.Bookmarks = [.. pendingRecordingBookmarks];
                pendingRecordingBookmarks.Clear();
                metadataModified = true;
            }

            if (!string.IsNullOrWhiteSpace(LiveScratchpadText))
            {
                savedRecording.Metadata.ManualNotes = LiveScratchpadText.Trim();
                LiveScratchpadText = "";
                metadataModified = true;
            }

            if (metadataModified)
            {
                savedRecording = library.UpdateMetadata(savedRecording);
            }

            if (!string.IsNullOrWhiteSpace(Settings.CalendarIcsSource))
            {
                try
                {
                    var calEvent = await calendarService.FindActiveOrUpcomingEventAsync(
                        Settings.CalendarIcsSource,
                        DateTimeOffset.Now,
                        leadWindowMinutes: 10,
                        lifetimeCancellation.Token);
                    if (calEvent is not null && !string.IsNullOrWhiteSpace(calEvent.Summary))
                    {
                        var safeTitle = FileNameSanitizer.SanitizedBaseName(calEvent.Summary);
                        if (!string.Equals(safeTitle, savedRecording.DisplayName, StringComparison.OrdinalIgnoreCase))
                        {
                            savedRecording = library.Rename(savedRecording, safeTitle);
                        }

                        if (calEvent.Attendees.Count > 0)
                        {
                            var attendeesNote = "Attendees: " + string.Join(", ", calEvent.Attendees.Take(8));
                            savedRecording.Metadata.Bookmarks ??= [];
                            if (!savedRecording.Metadata.Bookmarks.Any(b => b.Label.StartsWith("Attendees:", StringComparison.OrdinalIgnoreCase)))
                            {
                                savedRecording.Metadata.Bookmarks.Insert(0, new RecordingBookmark
                                {
                                    TimestampSeconds = 0,
                                    Label = attendeesNote
                                });
                                savedRecording = library.UpdateMetadata(savedRecording);
                            }
                        }
                    }
                }
                catch
                {
                    // Calendar enrichment is strictly best-effort and must never block saving a recording.
                }
            }

            if (Settings.EnablePostStopM4aArchival)
            {
                var archival = await new PostStopArchivalService()
                    .ArchiveRecordingAsync(library, savedRecording, lifetimeCancellation.Token);
                savedRecording = archival.Recording;
            }

            if (pendingAttachNoteId is { } attachNoteId)
            {
                pendingAttachNoteId = null;
                var targetNote = library.LoadRecordings().FirstOrDefault(r => r.Id == attachNoteId);
                if (targetNote is not null && File.Exists(savedRecording.AudioPath))
                {
                    var attached = library.AttachAudioToNote(
                        targetNote,
                        savedRecording.AudioPath,
                        savedRecording.Source,
                        savedRecording.StartedAt,
                        savedRecording.Metadata.EndedAt,
                        savedRecording.DurationSeconds,
                        savedRecording.Metadata.SegmentCount);
                    attached.Metadata.ChannelLayout = savedRecording.Metadata.ChannelLayout;
                    if (savedRecording.Metadata.Bookmarks is { Count: > 0 } capturedBookmarks)
                    {
                        attached.Metadata.Bookmarks ??= [];
                        attached.Metadata.Bookmarks.AddRange(capturedBookmarks);
                    }

                    if (!string.IsNullOrWhiteSpace(savedRecording.Metadata.ManualNotes))
                    {
                        attached.Metadata.ManualNotes = savedRecording.Metadata.ManualNotes;
                    }

                    attached = library.UpdateMetadata(attached);
                    if (savedRecording.Id != attached.Id)
                    {
                        try
                        {
                            library.Delete(savedRecording);
                        }
                        catch
                        {
                        }
                    }

                    savedRecording = attached;
                }
            }

            ResetRecordingState();
            await Library.RefreshAsync(lifetimeCancellation.Token);
            SelectedRecording = Library.Recordings.FirstOrDefault(item => item.Id == savedRecording.Id)
                ?? savedRecording;
            StatusMessage = result.CleanupWarnings.Count == 0
                ? L("RecordingSaved")
                : F("RecordingSavedCleanupWarning", result.CleanupWarnings[0]);

            if (Settings.CloudflareR2BackupEnabled && !Settings.LocalOnlyMode && HasCloudflareR2Credentials)
            {
                ObserveBackgroundTask(
                    TryAutoSyncCloudflareR2Async(),
                    "Cloudflare R2 auto-backup");
            }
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
                shouldCompress: () => Settings.CompressAudioBeforeUpload,
                shouldApplyVoiceClarity: () => Settings.EnablePreTranscribeVoiceClarity),
            isAutomaticTitleEnabled: () => Settings.AutoNameRecordings,
            reconcileInterruptedJobsOnConstruction: reconcileInterruptedJobs,
            isRecordingActive: () => IsRecording);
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
            HasFailedTranscriptionRecovery = false;
            lastFailedTranscriptionRecordingId = null;
            await Library.RefreshAsync(lifetimeCancellation.Token);
            if (selectedRecordingId is { } recordingId)
            {
                SelectedRecording = Library.AllRecordings.FirstOrDefault(recording => recording.Id == recordingId);
            }

            LoadSelectedSidecars();
            StatusMessage = Queue.QueueStatusText;

            var completedJob = state.JobId is { } completedJobId
                ? state.Snapshot.Jobs.FirstOrDefault(j => j.Id == completedJobId)
                : null;
            if (Settings.AutoNameRecordings &&
                completedJob?.RecordingID is { } completedId &&
                Library.AllRecordings.FirstOrDefault(r => r.Id == completedId) is { } completedRec &&
                IsGenericMeetingTitle(completedRec.DisplayName))
            {
                ObserveBackgroundTask(
                    TryAutoTitleRecordingAsync(completedRec),
                    "smart auto-title");
            }
        }
        else if (state.Stage == TranscriptionQueueStage.Failed)
        {
            var failedJob = state.JobId is { } failedJobId
                ? state.Snapshot.Jobs.FirstOrDefault(j => j.Id == failedJobId)
                : null;
            lastFailedTranscriptionRecordingId = failedJob?.RecordingID ?? SelectedRecording?.Id;
            HasFailedTranscriptionRecovery = lastFailedTranscriptionRecordingId is not null;
            OnPropertyChanged(nameof(CanFallbackFailedToLocalWhisper));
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
        if (!IsRecording || Interlocked.Exchange(ref handlingCaptureFault, 1) != 0)
        {
            return;
        }

        try
        {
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
            SystemDeviceId = Settings.SelectedSystemDevice?.Id,
            PreserveDualChannel = Settings.EnableDualChannelRecording && Settings.SelectedSource == AudioSource.MicAndSystem,
            TargetProcessName = Settings.TargetCaptureProcessName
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
        OnPropertyChanged(nameof(SelectedRecordingIsNoteOnly));
        OnPropertyChanged(nameof(CanRecordIntoSelectedNote));
        OnPropertyChanged(nameof(CanTransformSelectedNote));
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
        OnPropertyChanged(nameof(SelectedRecordingIsNoteOnly));
        OnPropertyChanged(nameof(CanRecordIntoSelectedNote));
        OnPropertyChanged(nameof(CanTransformSelectedNote));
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
        StopLiveCaptions();
        meetingAutoDetectService?.Dispose();
        meetingAutoDetectService = null;
        transcriptAutosaveTimer.Stop();
        transcriptAutosaveTimer.Tick -= OnTranscriptAutosaveTick;
        TranscriptSegments.CollectionChanged -= OnTranscriptSegmentsCollectionChanged;
        Interlocked.Increment(ref sidecarLoadVersion);
        var activeSidecarLoad = Interlocked.Exchange(ref sidecarLoadCancellation, null);
        activeSidecarLoad?.Cancel();
        activeSidecarLoad?.Dispose();
        var activeSummarize = Interlocked.Exchange(ref summarizeCancellation, null);
        activeSummarize?.Cancel();
        activeSummarize?.Dispose();
        sidecarLoadTask = Task.CompletedTask;
        Settings.PropertyChanged -= OnSettingsPropertyChanged;
        Settings.RecordingsFolderChangeRequested -= OnRecordingsFolderChangeRequested;
        DetachLibraryViewModel(Library);
        Library.Dispose();
        DetachRecordingViewModel(Recording);
        Recording.Dispose();
        Playback.PropertyChanged -= OnPlaybackPropertyChanged;
        Playback.NotificationRaised -= OnPlaybackNotificationRaised;
        Playback.PlaybackSpeedPreferenceChanged -= OnPlaybackSpeedPreferenceChanged;
        Playback.Dispose();
        recorder.CaptureFaulted -= OnCaptureFaulted;
        if (deviceMonitor is not null)
        {
            deviceMonitor.DeviceTopologyChanged -= OnAudioDeviceTopologyChanged;
            deviceMonitor.Dispose();
        }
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
        SweepTempDirectory(TranscriptionAudioPreparer.DefaultTemporaryDirectory(), TimeSpan.FromHours(1));
        SweepTempDirectory(Path.GetTempPath(), TimeSpan.FromDays(1));
    }

    private static void SweepTempDirectory(string directory, TimeSpan maxAge)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return;
            }

            var cutoff = DateTime.UtcNow - maxAge;
            foreach (var pattern in new[] { "wsr-trim-*", "wsr-upload-*", "wsr-chunk-*" })
            {
                foreach (var path in Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly))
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
        CrashLogService.WriteWarning("ui-banner", message);
        errorBannerTimer.Stop();
        errorBannerTimer.Start();
    }

    private void UpdateActiveTranscriptSegment(double positionSeconds)
    {
        if (TranscriptSegments.Count == 0)
        {
            if (ActiveTranscriptSegment is not null)
            {
                ActiveTranscriptSegment = null;
            }

            return;
        }

        TranscriptSegment? matched = null;
        foreach (var segment in TranscriptSegments)
        {
            if (segment.StartTime is not { } start)
            {
                continue;
            }

            var end = segment.EndTime ?? (start + 5.0);
            if (positionSeconds >= start - 0.05 && positionSeconds <= end + 0.05)
            {
                matched = segment;
                break;
            }
        }

        if (!ReferenceEquals(ActiveTranscriptSegment, matched))
        {
            ActiveTranscriptSegment = matched;
        }
    }

    public bool RenameSpeaker(string oldSpeaker, string newSpeaker)
    {
        var recording = SelectedRecording;
        if (recording is null || !CanMutateSelectedRecording)
        {
            return false;
        }

        var (updatedText, updatedSegments, replacedCount) = SpeakerRenamer.Rename(
            TranscriptText,
            TranscriptSegments,
            oldSpeaker,
            newSpeaker);
        if (replacedCount == 0 && string.Equals(updatedText, TranscriptText, StringComparison.Ordinal))
        {
            return false;
        }

        library.WriteTranscriptBundle(updatedText, updatedSegments, recording);
        suppressTranscriptChangeTracking = true;
        try
        {
            TranscriptText = updatedText;
            TranscriptSegments = new ObservableCollection<TranscriptSegment>(updatedSegments);
            isTranscriptDirty = false;
        }
        finally
        {
            suppressTranscriptChangeTracking = false;
        }

        Library.InvalidateTranscriptCache(recording.Id);
        InvalidateExportPreview();
        RefreshDerivedState();
        StatusMessage = $"Renamed speaker '{oldSpeaker.Trim()}' to '{newSpeaker.Trim()}'.";
        return true;
    }

    [RelayCommand]
    private async Task RunAudioSelfTestAsync()
    {
        AudioSelfTestStatusText = "Running audio self-test...";
        try
        {
            var service = new AudioSelfTestService();
            var report = await service.RunAsync(
                Settings.SelectedMicrophoneDevice?.Id,
                Settings.SelectedSystemDevice?.Id,
                FolderPath,
                lifetimeCancellation.Token);
            LastAudioSelfTestReport = report;
            var freeText = report.FreeDiskBytes is { } bytes
                ? $"Free disk: {FormatByteSize(bytes)}."
                : "";
            AudioSelfTestStatusText =
                $"Mic: {FormatSelfTestCheck(report.MicrophoneOk)} ({report.MicrophoneDetail}) | " +
                $"System: {FormatSelfTestCheck(report.LoopbackOk)} ({report.LoopbackDetail}) | " +
                $"AAC: {FormatSelfTestCheck(report.MediaFoundationAacOk, "WAV Fallback")} | {freeText}";
            StatusMessage = report.AllCoreChecksPassed
                ? "Audio self-test passed."
                : "Audio self-test found an issue — see Settings for details.";
        }
        catch (Exception ex)
        {
            AudioSelfTestStatusText = $"Self-test failed: {ex.Message}";
            ShowError(AudioSelfTestStatusText);
        }
    }

    [RelayCommand]
    private void AddLiveBookmark(string? label = null)
    {
        if (IsRecording)
        {
            var timestamp = Recording.CurrentDuration.TotalSeconds;
            var bookmark = new RecordingBookmark
            {
                TimestampSeconds = timestamp,
                Label = string.IsNullOrWhiteSpace(label) ? $"Bookmark {pendingRecordingBookmarks.Count + 1}" : label.Trim()
            };
            pendingRecordingBookmarks.Add(bookmark);
            StatusMessage = $"Added bookmark '{bookmark.Label}' at {FormatDuration(TimeSpan.FromSeconds(timestamp))}.";
            return;
        }

        var selected = SelectedRecording;
        if (selected is null || !CanMutateSelectedRecording)
        {
            return;
        }

        selected.Metadata.Bookmarks ??= [];
        var position = Playback.PlaybackPositionSeconds;
        var itemBookmark = new RecordingBookmark
        {
            TimestampSeconds = position,
            Label = string.IsNullOrWhiteSpace(label) ? $"Bookmark {selected.Metadata.Bookmarks.Count + 1}" : label.Trim()
        };
        selected.Metadata.Bookmarks.Add(itemBookmark);
        library.UpdateMetadata(selected);
        RefreshSelectedRecordingBookmarks(selected);
        InvalidateExportPreview();
        StatusMessage = $"Added bookmark '{itemBookmark.Label}' at {FormatDuration(TimeSpan.FromSeconds(position))}.";
    }

    [RelayCommand]
    private void JumpToBookmark(RecordingBookmark? bookmark)
    {
        if (bookmark is null || SelectedRecording is null)
        {
            return;
        }

        Playback.PlaybackPositionSeconds = Math.Clamp(
            bookmark.TimestampSeconds,
            0,
            Playback.SelectedRecordingDurationSeconds);
        StatusMessage = $"Jumped to bookmark '{bookmark.Label}' ({FormatDuration(TimeSpan.FromSeconds(bookmark.TimestampSeconds))}).";
    }

    [RelayCommand]
    private void JumpToChapter(RecordingChapter? chapter)
    {
        if (chapter is null || SelectedRecording is null)
        {
            return;
        }

        Playback.PlaybackPositionSeconds = Math.Clamp(
            chapter.TimestampSeconds,
            0,
            Playback.SelectedRecordingDurationSeconds);
        StatusMessage = $"Jumped to chapter '{chapter.Title}' ({FormatDuration(TimeSpan.FromSeconds(chapter.TimestampSeconds))}).";
    }

    [RelayCommand]
    private async Task GenerateChaptersAsync()
    {
        var recording = SelectedRecording;
        if (recording is null || !CanMutateSelectedRecording || IsGeneratingChapters || string.IsNullOrWhiteSpace(TranscriptText))
        {
            return;
        }

        IsGeneratingChapters = true;
        StatusMessage = "Generating topic chapters...";
        try
        {
            IReadOnlyList<RecordingChapter> chapters;
            if (HasSummaryProviderReady)
            {
                using var handler = new LocalOnlyHttpMessageHandler(() => Settings.LocalOnlyMode);
                using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(3) };
                var chat = new OpenAICompatibleChatProvider(client);
                var endpoint = Settings.SelectedTextProvider == TextAIProvider.OpenAICompatible
                    ? Settings.CustomLlmEndpoint
                    : "https://api.openai.com/v1";
                var model = Settings.SelectedTextProvider == TextAIProvider.OpenAICompatible
                    ? Settings.CustomLlmModel
                    : Environment.GetEnvironmentVariable("OPENAI_SUMMARY_MODEL") ?? "gpt-4.1-mini";
                var apiKey = Settings.HasApiKey(AIProvider.OpenAI)
                    ? new ProcessApiKeyEnvironment(secretProvider).ReadApiKey(AIProvider.OpenAI)
                    : null;
                chapters = await chat.GenerateChaptersAsync(
                    TranscriptText,
                    TranscriptSegments,
                    recording.DurationSeconds,
                    endpoint,
                    model,
                    apiKey,
                    lifetimeCancellation.Token);
            }
            else
            {
                chapters = OpenAICompatibleChatProvider.GenerateHeuristicChapters(
                    TranscriptSegments,
                    recording.DurationSeconds);
            }

            recording.Metadata.Chapters = [.. chapters];
            library.UpdateMetadata(recording);
            RefreshSelectedRecordingChapters(recording);
            InvalidateExportPreview();
            StatusMessage = chapters.Count > 0
                ? $"Generated {chapters.Count} chapter(s) for '{recording.DisplayName}'."
                : "Not enough timestamped segments to generate chapters.";
        }
        catch (Exception ex)
        {
            ShowError($"Could not generate chapters: {ExceptionMessage(ex)}");
        }
        finally
        {
            IsGeneratingChapters = false;
        }
    }

    public void UpdateSelectedRecordingTags(string rawTags)
    {
        var selected = SelectedRecording;
        if (selected is null || !CanMutateSelectedRecording)
        {
            return;
        }

        var parsed = (rawTags ?? "")
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => t.TrimStart('#').Trim())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        selected.Metadata.Tags = parsed;
        library.UpdateMetadata(selected);
        InvalidateExportPreview();
        _ = Library.RefreshAsync(lifetimeCancellation.Token);
        StatusMessage = parsed.Count > 0
            ? $"Updated tags: {string.Join(", ", parsed.Select(t => $"#{t}"))}"
            : $"Cleared tags for '{selected.DisplayName}'.";
    }

    [RelayCommand]
    private async Task OffloadSelectedRecordingAudioAsync()
    {
        var selected = SelectedRecording;
        if (selected is null || !CanOffloadSelectedRecordingAudio)
        {
            return;
        }

        if (!TryBuildCloudflareR2Configuration(out var config, out var validationError))
        {
            ShowError(validationError);
            return;
        }

        using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCancellation.Token);
        cloudBackupCancellation = operationCts;
        IsCloudBackupBusy = true;
        CloudBackupStatusText = $"Verifying '{selected.DisplayName}' in Cloudflare R2 before freeing local space...";
        try
        {
            Playback.StopPlayback(resetPosition: true);
            using var service = CreateCloudBackupService(config!);
            var freed = await service.OffloadLocalAudioAsync(library, selected, operationCts.Token);
            await Library.RefreshAsync(operationCts.Token);
            SelectedRecording = Library.Recordings.FirstOrDefault(r => r.Id == selected.Id);
            CloudBackupStatusText = $"Freed {FormatByteSize(freed)} locally. Audio remains safely archived in Cloudflare R2.";
            StatusMessage = CloudBackupStatusText;
        }
        catch (Exception ex)
        {
            CloudBackupStatusText = $"Could not offload audio: {ExceptionMessage(ex)}";
            ShowError(CloudBackupStatusText);
        }
        finally
        {
            if (ReferenceEquals(cloudBackupCancellation, operationCts))
            {
                cloudBackupCancellation = null;
            }

            IsCloudBackupBusy = false;
            OnPropertyChanged(nameof(IsSelectedRecordingOffloaded));
            OnPropertyChanged(nameof(CanOffloadSelectedRecordingAudio));
        }
    }

    [RelayCommand]
    private async Task DownloadSelectedRecordingAudioAsync()
    {
        var selected = SelectedRecording;
        if (selected is null || IsCloudBackupBusy)
        {
            return;
        }

        if (!TryBuildCloudflareR2Configuration(out var config, out var validationError))
        {
            ShowError(validationError);
            return;
        }

        using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCancellation.Token);
        cloudBackupCancellation = operationCts;
        IsCloudBackupBusy = true;
        CloudBackupStatusText = $"Downloading '{selected.DisplayName}' audio from Cloudflare R2...";
        try
        {
            using var service = CreateCloudBackupService(config!);
            var bytes = await service.DownloadOffloadedAudioAsync(library, selected, operationCts.Token);
            await Library.RefreshAsync(operationCts.Token);
            SelectedRecording = Library.Recordings.FirstOrDefault(r => r.Id == selected.Id);
            CloudBackupStatusText = $"Downloaded {FormatByteSize(bytes)} from Cloudflare R2. Ready to play.";
            StatusMessage = CloudBackupStatusText;
        }
        catch (Exception ex)
        {
            CloudBackupStatusText = $"Could not download audio from R2: {ExceptionMessage(ex)}";
            ShowError(CloudBackupStatusText);
        }
        finally
        {
            if (ReferenceEquals(cloudBackupCancellation, operationCts))
            {
                cloudBackupCancellation = null;
            }

            IsCloudBackupBusy = false;
            OnPropertyChanged(nameof(IsSelectedRecordingOffloaded));
            OnPropertyChanged(nameof(CanOffloadSelectedRecordingAudio));
        }
    }

    [RelayCommand]
    private async Task OffloadOlderRecordingsAsync()
    {
        if (IsCloudBackupBusy)
        {
            return;
        }

        if (!TryBuildCloudflareR2Configuration(out var config, out var validationError))
        {
            ShowError(validationError);
            return;
        }

        using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCancellation.Token);
        cloudBackupCancellation = operationCts;
        IsCloudBackupBusy = true;
        var days = Math.Max(1, Settings.AutoOffloadDays);
        CloudBackupStatusText = $"Freeing local audio for verified R2 recordings older than {days} days...";
        try
        {
            using var service = CreateCloudBackupService(config!);
            var summary = await service.OffloadOlderVerifiedRecordingsAsync(library, days, operationCts.Token);
            if (summary.RecordingsOffloaded > 0)
            {
                await Library.RefreshAsync(operationCts.Token);
            }

            CloudBackupStatusText =
                $"Freed {FormatByteSize(summary.BytesFreed)} across {summary.RecordingsOffloaded} recording(s) (skipped {summary.RecordingsSkipped}).";
            StatusMessage = CloudBackupStatusText;
        }
        catch (Exception ex)
        {
            CloudBackupStatusText = $"Space offload failed: {ExceptionMessage(ex)}";
            ShowError(CloudBackupStatusText);
        }
        finally
        {
            if (ReferenceEquals(cloudBackupCancellation, operationCts))
            {
                cloudBackupCancellation = null;
            }

            IsCloudBackupBusy = false;
        }
    }

    [RelayCommand]
    private async Task StartDetectedMeetingRecordingAsync()
    {
        DetectedMeetingPromptText = "";
        if (!IsRecording)
        {
            await ToggleRecordingAsync();
        }
    }

    [RelayCommand]
    private void DismissMeetingDetected()
    {
        DetectedMeetingPromptText = "";
    }

    private void StartMeetingAutoDetect()
    {
        if (meetingAutoDetectService is not null)
        {
            return;
        }

        meetingAutoDetectService = new MeetingAutoDetectService(
            isEnabled: () => Settings.EnableMeetingAutoDetect && !disposed && !shuttingDown,
            isRecording: () => IsRecording);
        meetingAutoDetectService.MeetingDetected += evt =>
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            void ShowPrompt()
            {
                if (!IsRecording && Settings.EnableMeetingAutoDetect)
                {
                    DetectedMeetingPromptText = $"Meeting detected ({evt.AppDisplayName}) — start recording with WSR?";
                }
            }

            if (dispatcher is null || dispatcher.CheckAccess())
            {
                ShowPrompt();
            }
            else if (!dispatcher.HasShutdownStarted)
            {
                dispatcher.BeginInvoke(ShowPrompt, DispatcherPriority.Background);
            }
        };
        meetingAutoDetectService.Start();
    }

    private void StartLiveCaptionsIfEnabled()
    {
        StopLiveCaptions();
        if (!Settings.EnableLiveCaptions)
        {
            return;
        }

        liveCaptionsService = new LiveCaptionsService(
            activeAudioPathProvider: () => Recording.ActiveSegmentPath,
            modelIdProvider: () => Settings.LocalWhisperModel,
            modelManager: WhisperModels);
        liveCaptionsService.CaptionUpdated += text =>
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            void UpdateCaption()
            {
                if (IsRecording && Settings.EnableLiveCaptions)
                {
                    LiveCaptionText = text;
                }
            }

            if (dispatcher is null || dispatcher.CheckAccess())
            {
                UpdateCaption();
            }
            else if (!dispatcher.HasShutdownStarted)
            {
                dispatcher.BeginInvoke(UpdateCaption, DispatcherPriority.Background);
            }
        };
        liveCaptionsService.Start();
    }

    private void StopLiveCaptions()
    {
        liveCaptionsService?.Dispose();
        liveCaptionsService = null;
        LiveCaptionText = "";
    }

    private void CheckSilenceAutoPauseGuard()
    {
        if (!IsRecording || IsRecordingPaused || Settings.SilenceAutoPauseMinutes <= 0)
        {
            return;
        }

        var triggered = silenceAutoPauseTracker.Update(
            Recording.MicrophoneLevel,
            Recording.SystemLevel,
            TimeSpan.FromMinutes(Settings.SilenceAutoPauseMinutes),
            DateTimeOffset.UtcNow,
            out _);
        if (!triggered || Interlocked.Exchange(ref silenceAutoPauseInFlight, 1) != 0)
        {
            return;
        }

        _ = AutoPauseAfterExtendedSilenceAsync();
    }

    private async Task AutoPauseAfterExtendedSilenceAsync()
    {
        try
        {
            if (IsRecording && !IsRecordingPaused)
            {
                await Recording.PauseAsync(RecordingPauseReason.Manual, lifetimeCancellation.Token);
                StopLiveCaptions();
                StatusMessage = $"Auto-paused recording after {Settings.SilenceAutoPauseMinutes} minutes of continuous silence (Lupa-Stop Guard).";
            }
        }
        catch
        {
        }
        finally
        {
            Interlocked.Exchange(ref silenceAutoPauseInFlight, 0);
        }
    }

    public event EventHandler? RenameRequested;
    public event EventHandler? ManageTagsRequested;

    [RelayCommand]
    private void RequestRenameSelected(RecordingItem? recording = null)
    {
        if (recording is not null && !ReferenceEquals(SelectedRecording, recording))
        {
            SelectedRecording = recording;
        }

        if (SelectedRecording is null || !CanMutateSelectedRecording)
        {
            return;
        }

        RenameDraft = SelectedRecording.DisplayName;
        RenameRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void RequestManageTags(RecordingItem? recording = null)
    {
        if (recording is not null && !ReferenceEquals(SelectedRecording, recording))
        {
            SelectedRecording = recording;
        }

        if (SelectedRecording is null || !CanMutateSelectedRecording)
        {
            return;
        }

        ManageTagsRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ToggleFavoriteSelected()
    {
        var selected = SelectedRecording;
        if (selected is null || !CanMutateSelectedRecording)
        {
            return;
        }

        selected.Metadata.IsFavorite = !selected.Metadata.IsFavorite;
        library.UpdateMetadata(selected);
        IsSelectedRecordingFavorite = selected.Metadata.IsFavorite;
        InvalidateExportPreview();
        StatusMessage = selected.Metadata.IsFavorite
            ? $"Marked '{selected.DisplayName}' as favorite."
            : $"Removed '{selected.DisplayName}' from favorites.";
    }

    private async Task TryAutoSyncCloudflareR2Async()
    {
        if (IsCloudBackupBusy || IsRecording || Settings.LocalOnlyMode || !Settings.CloudflareR2BackupEnabled)
        {
            return;
        }

        if (!TryBuildCloudflareR2Configuration(out var config, out _))
        {
            return;
        }

        using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCancellation.Token);
        cloudBackupCancellation = operationCts;
        IsCloudBackupBusy = true;
        CloudBackupStatusText = $"Auto-backing up to Cloudflare R2 '{config!.BucketName}'...";
        try
        {
            using var service = CreateCloudBackupService(config);
            var summary = await service.SyncAllAsync(library, operationCts.Token);
            if (!summary.PausedBecauseRecordingOrAirGapped && summary.FilesUploaded > 0)
            {
                CloudBackupStatusText =
                    $"Auto-backup complete: uploaded {summary.FilesUploaded} file(s) ({FormatByteSize(summary.BytesUploaded)}).";
            }
            else if (!summary.PausedBecauseRecordingOrAirGapped)
            {
                CloudBackupStatusText = "Cloudflare R2 backup is up to date.";
            }
        }
        finally
        {
            if (ReferenceEquals(cloudBackupCancellation, operationCts))
            {
                cloudBackupCancellation = null;
            }

            IsCloudBackupBusy = false;
        }
    }

    [RelayCommand]
    private void ExportToObsidian()
    {
        var selected = SelectedRecording;
        if (selected is null || !HasTranscriptText)
        {
            return;
        }

        var vaultPath = Settings.ObsidianVaultPath;
        if (string.IsNullOrWhiteSpace(vaultPath))
        {
            ShowError("Configure your Obsidian vault folder in Settings before exporting.");
            return;
        }

        try
        {
            var path = TranscriptExporter.ExportToObsidianVault(
                selected,
                vaultPath,
                TranscriptText,
                SummaryText,
                CurrentTranscriptExportLabels(selected.Source));
            LastExportPath = path;
            StatusMessage = $"Exported note to Obsidian: {Path.GetFileName(path)}";
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    public async Task<string> AskSelectedRecordingsAsync(
        string question,
        IReadOnlyList<RecordingItem> recordings,
        CancellationToken cancellationToken = default)
    {
        var contexts = new List<ScopedMeetingContext>(recordings.Count);
        foreach (var item in recordings)
        {
            var text = File.Exists(item.TranscriptPath) ? await File.ReadAllTextAsync(item.TranscriptPath, cancellationToken) : "";
            var summary = File.Exists(item.SummaryPath) ? await File.ReadAllTextAsync(item.SummaryPath, cancellationToken) : "";
            var combined = string.IsNullOrWhiteSpace(summary) ? text : $"{summary}\n\n{text}";
            if (combined.Length > 12_000)
            {
                combined = combined[..12_000];
            }

            if (!string.IsNullOrWhiteSpace(combined))
            {
                contexts.Add(new ScopedMeetingContext(item.Id, item.DisplayName, item.StartedAt, combined));
            }
        }

        var handler = new LocalOnlyHttpMessageHandler(() => Settings.LocalOnlyMode);
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };
        var chat = new OpenAICompatibleChatProvider(client);
        var endpoint = Settings.SelectedTextProvider == TextAIProvider.OpenAICompatible
            ? Settings.CustomLlmEndpoint
            : "https://api.openai.com/v1";
        var model = Settings.SelectedTextProvider == TextAIProvider.OpenAICompatible
            ? Settings.CustomLlmModel
            : Environment.GetEnvironmentVariable("OPENAI_SUMMARY_MODEL") ?? "gpt-4.1-mini";
        var apiKey = Settings.HasApiKey(AIProvider.OpenAI)
            ? new ProcessApiKeyEnvironment(secretProvider).ReadApiKey(AIProvider.OpenAI)
            : null;
        return await chat.AskScopedMeetingsAsync(question, contexts, endpoint, model, apiKey, cancellationToken);
    }

    private static string FormatSelfTestCheck(bool passed, string fallbackLabel = "[check]")
    {
        return passed ? "[ok]" : fallbackLabel;
    }

    [RelayCommand]
    private void ToggleSummaryViewMode()
    {
        ShowRawSummaryMarkdown = !ShowRawSummaryMarkdown;
    }

    [RelayCommand]
    private void OpenLogsFolder()
    {
        try
        {
            var directory = CrashLogService.LogsDirectory;
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo("explorer.exe", directory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    public void SaveCloudflareR2Secrets(
        string? accessKeyId,
        string? secretAccessKey,
        string? encryptionPassphrase)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(accessKeyId))
            {
                Settings.WriteNamedSecret(R2AccessKeySecretName, accessKeyId);
            }

            if (!string.IsNullOrWhiteSpace(secretAccessKey))
            {
                Settings.WriteNamedSecret(R2SecretKeySecretName, secretAccessKey);
            }

            if (!string.IsNullOrWhiteSpace(encryptionPassphrase))
            {
                Settings.WriteNamedSecret(R2PassphraseSecretName, encryptionPassphrase);
            }

            RefreshCloudflareR2CredentialState();
            CloudBackupStatusText = "Saved Cloudflare R2 credentials in Windows Credential Manager.";
            StatusMessage = CloudBackupStatusText;
        }
        catch (Exception ex)
        {
            CloudBackupStatusText = $"Could not save Cloudflare R2 credentials: {ExceptionMessage(ex)}";
            ShowError(CloudBackupStatusText);
        }
    }

    [RelayCommand]
    private void ForgetCloudflareR2Secrets()
    {
        Settings.DeleteNamedSecret(R2AccessKeySecretName);
        Settings.DeleteNamedSecret(R2SecretKeySecretName);
        Settings.DeleteNamedSecret(R2PassphraseSecretName);
        RefreshCloudflareR2CredentialState();
        CloudBackupStatusText = "Removed saved Cloudflare R2 credentials.";
        StatusMessage = CloudBackupStatusText;
    }

    public void RefreshCloudflareR2CredentialState()
    {
        var hasAccess = !string.IsNullOrWhiteSpace(Settings.ReadNamedSecret(R2AccessKeySecretName));
        var hasSecret = !string.IsNullOrWhiteSpace(Settings.ReadNamedSecret(R2SecretKeySecretName));
        var hasPassphrase = !string.IsNullOrWhiteSpace(Settings.ReadNamedSecret(R2PassphraseSecretName));

        HasCloudflareR2Credentials = hasAccess && hasSecret && (!Settings.CloudflareR2EncryptBackups || hasPassphrase);
        CloudflareR2CredentialStatusText = HasCloudflareR2Credentials
            ? Settings.CloudflareR2EncryptBackups
                ? "R2 keys and encryption passphrase are stored securely."
                : "R2 keys are stored securely (encryption disabled)."
            : Settings.CloudflareR2EncryptBackups
                ? "Enter R2 Access Key ID, Secret Access Key, and an AES-256-GCM passphrase."
                : "Enter R2 Access Key ID and Secret Access Key to connect.";
    }

    [RelayCommand]
    private async Task TestCloudflareR2ConnectionAsync()
    {
        if (IsCloudBackupBusy)
        {
            return;
        }

        if (!TryBuildCloudflareR2Configuration(out var config, out var validationError))
        {
            CloudBackupStatusText = validationError;
            ShowError(validationError);
            return;
        }

        using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCancellation.Token);
        cloudBackupCancellation = operationCts;
        IsCloudBackupBusy = true;
        CloudBackupStatusText = $"Testing connection to Cloudflare R2 bucket '{config!.BucketName}'...";
        try
        {
            using var service = CreateCloudBackupService(config);
            await service.TestConnectionAsync(operationCts.Token);
            CloudBackupStatusText = $"Connected to Cloudflare R2 bucket '{config.BucketName}'.";
            StatusMessage = CloudBackupStatusText;
        }
        catch (OperationCanceledException) when (operationCts.IsCancellationRequested)
        {
            CloudBackupStatusText = "Cloudflare R2 connection test canceled.";
        }
        catch (Exception ex)
        {
            CloudBackupStatusText = $"Cloudflare R2 connection failed: {ExceptionMessage(ex)}";
            ShowError(CloudBackupStatusText);
        }
        finally
        {
            if (ReferenceEquals(cloudBackupCancellation, operationCts))
            {
                cloudBackupCancellation = null;
            }

            IsCloudBackupBusy = false;
        }
    }

    [RelayCommand]
    private async Task SyncCloudflareR2NowAsync()
    {
        if (IsCloudBackupBusy)
        {
            return;
        }

        if (!TryBuildCloudflareR2Configuration(out var config, out var validationError))
        {
            CloudBackupStatusText = validationError;
            ShowError(validationError);
            return;
        }

        using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCancellation.Token);
        cloudBackupCancellation = operationCts;
        IsCloudBackupBusy = true;
        CloudBackupStatusText = $"Syncing recordings to Cloudflare R2 bucket '{config!.BucketName}'...";
        try
        {
            using var service = CreateCloudBackupService(config);
            var summary = await service.SyncAllAsync(library, operationCts.Token);
            CloudBackupStatusText = summary.PausedBecauseRecordingOrAirGapped
                ? "Backup paused because recording is active or Local-Only Mode is enabled."
                : $"Sync complete: uploaded {summary.FilesUploaded} file(s) ({FormatByteSize(summary.BytesUploaded)}), skipped {summary.FilesSkippedUnchanged} unchanged.";
            StatusMessage = CloudBackupStatusText;
        }
        catch (OperationCanceledException) when (operationCts.IsCancellationRequested)
        {
            CloudBackupStatusText = "Cloudflare R2 sync canceled.";
        }
        catch (Exception ex)
        {
            CloudBackupStatusText = $"Cloudflare R2 sync failed: {ExceptionMessage(ex)}";
            ShowError(CloudBackupStatusText);
        }
        finally
        {
            if (ReferenceEquals(cloudBackupCancellation, operationCts))
            {
                cloudBackupCancellation = null;
            }

            IsCloudBackupBusy = false;
        }
    }

    [RelayCommand]
    private async Task RestoreCloudflareR2MissingAsync()
    {
        if (IsCloudBackupBusy)
        {
            return;
        }

        if (!TryBuildCloudflareR2Configuration(out var config, out var validationError))
        {
            CloudBackupStatusText = validationError;
            ShowError(validationError);
            return;
        }

        using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCancellation.Token);
        cloudBackupCancellation = operationCts;
        IsCloudBackupBusy = true;
        CloudBackupStatusText = $"Restoring missing files from Cloudflare R2 bucket '{config!.BucketName}'...";
        try
        {
            using var service = CreateCloudBackupService(config);
            var summary = await service.RestoreMissingAsync(library.FolderPath, operationCts.Token);
            if (summary.FilesRestored > 0)
            {
                await Library.RefreshAsync(operationCts.Token);
            }

            CloudBackupStatusText =
                $"Restore complete: restored {summary.FilesRestored} file(s) ({FormatByteSize(summary.BytesRestored)}), skipped {summary.FilesSkippedAlreadyLocal} already local.";
            StatusMessage = CloudBackupStatusText;
        }
        catch (OperationCanceledException) when (operationCts.IsCancellationRequested)
        {
            CloudBackupStatusText = "Cloudflare R2 restore canceled.";
        }
        catch (Exception ex)
        {
            CloudBackupStatusText = $"Cloudflare R2 restore failed: {ExceptionMessage(ex)}";
            ShowError(CloudBackupStatusText);
        }
        finally
        {
            if (ReferenceEquals(cloudBackupCancellation, operationCts))
            {
                cloudBackupCancellation = null;
            }

            IsCloudBackupBusy = false;
        }
    }

    [RelayCommand]
    private void CancelCloudBackup()
    {
        try
        {
            cloudBackupCancellation?.Cancel();
        }
        catch
        {
        }
    }

    private bool TryBuildCloudflareR2Configuration(
        out CloudflareR2Configuration? configuration,
        out string error)
    {
        configuration = null;
        if (Settings.LocalOnlyMode)
        {
            error = "Disable Local-Only Mode before connecting to Cloudflare R2.";
            return false;
        }

        var accountId = Settings.CloudflareR2AccountId?.Trim() ?? "";
        var bucketName = Settings.CloudflareR2BucketName?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(bucketName))
        {
            error = "Enter both your Cloudflare Account ID and R2 Bucket Name first.";
            return false;
        }

        var accessKey = Settings.ReadNamedSecret(R2AccessKeySecretName);
        var secretKey = Settings.ReadNamedSecret(R2SecretKeySecretName);
        if (string.IsNullOrWhiteSpace(accessKey) || string.IsNullOrWhiteSpace(secretKey))
        {
            error = "Save your Cloudflare R2 Access Key ID and Secret Access Key first.";
            return false;
        }

        var passphrase = Settings.ReadNamedSecret(R2PassphraseSecretName);
        if (Settings.CloudflareR2EncryptBackups && string.IsNullOrWhiteSpace(passphrase))
        {
            error = "Save an AES-256-GCM encryption passphrase (or disable client-side encryption) before syncing.";
            return false;
        }

        configuration = new CloudflareR2Configuration(
            accountId,
            bucketName,
            accessKey,
            secretKey,
            EncryptBackups: Settings.CloudflareR2EncryptBackups,
            EncryptionPassphrase: passphrase);
        error = "";
        return true;
    }

    private CloudflareR2BackupService CreateCloudBackupService(CloudflareR2Configuration config)
    {
        if (CloudBackupServiceFactory is not null)
        {
            return CloudBackupServiceFactory(config, library.FolderPath);
        }

        return new CloudflareR2BackupService(
            config,
            library.FolderPath,
            isLocalOnlyMode: () => Settings.LocalOnlyMode,
            isRecordingActive: () => IsRecording);
    }

    public void RefreshWhisperModelState()
    {
        try
        {
            var modelId = string.IsNullOrWhiteSpace(Settings.LocalWhisperModel)
                ? "base"
                : Settings.LocalWhisperModel;
            var descriptor = WhisperModelManager.ResolveDescriptor(modelId);
            var installed = WhisperModels.IsModelInstalled(descriptor.Id);
            IsSelectedWhisperModelInstalled = installed;
            if (!IsDownloadingWhisperModel)
            {
                WhisperDownloadProgressPercent = installed ? 100 : 0;
                WhisperModelStatusText = installed
                    ? $"{descriptor.DisplayName} is installed locally."
                    : $"{descriptor.DisplayName} is not downloaded yet.";
            }
        }
        catch (Exception ex)
        {
            IsSelectedWhisperModelInstalled = false;
            WhisperModelStatusText = ExceptionMessage(ex);
        }
    }

    [RelayCommand]
    private async Task DownloadSelectedWhisperModelAsync()
    {
        if (IsDownloadingWhisperModel)
        {
            return;
        }

        if (Settings.LocalOnlyMode)
        {
            WhisperModelStatusText = "Local-Only Mode is active. Temporarily disable it to download a Whisper model, or copy the GGML .bin file into the Models folder manually.";
            ShowError(WhisperModelStatusText);
            return;
        }

        var modelId = string.IsNullOrWhiteSpace(Settings.LocalWhisperModel)
            ? "base"
            : Settings.LocalWhisperModel;
        using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCancellation.Token);
        whisperDownloadCancellation = operationCts;
        IsDownloadingWhisperModel = true;
        WhisperDownloadProgressPercent = 0;
        WhisperModelStatusText = $"Downloading Whisper model '{modelId}'...";
        try
        {
            var progress = new Progress<double>(ratio =>
            {
                var percent = Math.Clamp(ratio * 100.0, 0, 100);
                WhisperDownloadProgressPercent = percent;
                WhisperModelStatusText = $"Downloading Whisper model '{modelId}'... {percent:0}%";
            });
            await WhisperModels.DownloadModelAsync(modelId, progress, operationCts.Token);
            IsSelectedWhisperModelInstalled = true;
            WhisperDownloadProgressPercent = 100;
            WhisperModelStatusText = $"Whisper model '{modelId}' downloaded and ready for offline transcription.";
            StatusMessage = WhisperModelStatusText;
        }
        catch (OperationCanceledException) when (operationCts.IsCancellationRequested)
        {
            WhisperModelStatusText = $"Canceled download for Whisper model '{modelId}'.";
            WhisperDownloadProgressPercent = IsSelectedWhisperModelInstalled ? 100 : 0;
        }
        catch (Exception ex)
        {
            WhisperModelStatusText = $"Whisper model download failed: {ExceptionMessage(ex)}";
            ShowError(WhisperModelStatusText);
        }
        finally
        {
            if (ReferenceEquals(whisperDownloadCancellation, operationCts))
            {
                whisperDownloadCancellation = null;
            }

            IsDownloadingWhisperModel = false;
        }
    }

    [RelayCommand]
    private void CancelWhisperDownload()
    {
        try
        {
            whisperDownloadCancellation?.Cancel();
        }
        catch
        {
        }
    }

    [RelayCommand]
    private void DeleteSelectedWhisperModel()
    {
        if (IsDownloadingWhisperModel)
        {
            return;
        }

        try
        {
            var modelId = string.IsNullOrWhiteSpace(Settings.LocalWhisperModel)
                ? "base"
                : Settings.LocalWhisperModel;
            var deleted = WhisperModels.DeleteModel(modelId);
            RefreshWhisperModelState();
            WhisperModelStatusText = deleted
                ? $"Deleted local Whisper model '{modelId}'."
                : $"Whisper model '{modelId}' is not currently installed.";
            StatusMessage = WhisperModelStatusText;
        }
        catch (Exception ex)
        {
            ShowError(ExceptionMessage(ex));
        }
    }

    [RelayCommand]
    private async Task CheckWhisperWorkerHealthAsync()
    {
        WhisperModelStatusText = "Checking isolated WSR.Worker process...";
        try
        {
            var workerClient = new LocalWhisperWorkerClient();
            var healthy = await workerClient.CheckHealthAsync(lifetimeCancellation.Token);
            WhisperModelStatusText = healthy
                ? "WSR.Worker is healthy (isolated Whisper.net CPU/Vulkan runtime ready)."
                : "WSR.Worker did not respond with a healthy status.";
            StatusMessage = WhisperModelStatusText;
        }
        catch (Exception ex)
        {
            WhisperModelStatusText = $"WSR.Worker check failed: {ExceptionMessage(ex)}";
            ShowError(WhisperModelStatusText);
        }
    }

    [RelayCommand]
    private void OpenModelsFolder()
    {
        try
        {
            var directory = WhisperModels.ModelsDirectory;
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo("explorer.exe", directory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    [RelayCommand]
    private void DismissError()
    {
        errorBannerTimer.Stop();
        ErrorBannerText = "";
        HasFailedTranscriptionRecovery = false;
    }

    public bool CanFallbackFailedToLocalWhisper =>
        HasFailedTranscriptionRecovery &&
        Settings.SelectedProvider != AIProvider.LocalWhisper;

    public bool CanBulkRenameSpeakers =>
        SelectedRecording is not null &&
        !IsBusy &&
        (TranscriptSegments.Count > 0 || !string.IsNullOrWhiteSpace(TranscriptText));

    public IReadOnlyList<string> GetSelectedRecordingSpeakers()
    {
        var speakers = TranscriptSegments
            .Select(s => s.Speaker?.Trim() ?? "")
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (speakers.Count == 0 && !string.IsNullOrWhiteSpace(TranscriptText))
        {
            foreach (var line in TranscriptText.Split('\n'))
            {
                var idx = line.IndexOf(':');
                if (idx > 0 && idx <= 32)
                {
                    var candidate = line[..idx].Trim();
                    if (!string.IsNullOrWhiteSpace(candidate) && !speakers.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                    {
                        speakers.Add(candidate);
                    }
                }
            }
        }

        return speakers;
    }

    public bool BulkRenameSpeaker(string oldSpeaker, string newSpeaker)
    {
        var recording = SelectedRecording;
        if (recording is null || string.IsNullOrWhiteSpace(oldSpeaker) || string.IsNullOrWhiteSpace(newSpeaker))
        {
            return false;
        }

        if (!FlushTranscriptEdits())
        {
            return false;
        }

        try
        {
            var (updatedText, updatedSegments, replacedCount) = SpeakerRenamer.Rename(
                TranscriptText,
                TranscriptSegments.ToList(),
                oldSpeaker,
                newSpeaker);

            var updatedSummary = SpeakerRenamer.RenameInSummary(SummaryText, oldSpeaker, newSpeaker);

            suppressTranscriptChangeTracking = true;
            try
            {
                TranscriptText = updatedText;
                TranscriptSegments.Clear();
                foreach (var seg in updatedSegments)
                {
                    TranscriptSegments.Add(seg);
                }

                if (!string.Equals(SummaryText, updatedSummary, StringComparison.Ordinal))
                {
                    SummaryText = updatedSummary;
                }
            }
            finally
            {
                suppressTranscriptChangeTracking = false;
            }

            library.WriteTranscript(updatedText, recording);
            library.WriteTranscriptSegments(updatedSegments, recording);
            if (!string.IsNullOrWhiteSpace(updatedSummary))
            {
                library.WriteSummary(updatedSummary, recording);
            }

            isExportPreviewInvalidated = true;
            OnPropertyChanged(nameof(ExportPreviewText));
            StatusMessage = $"Renamed speaker '{oldSpeaker.Trim()}' to '{newSpeaker.Trim()}' ({replacedCount} segment(s) updated).";
            return true;
        }
        catch (Exception ex)
        {
            ShowError($"Speaker rename failed: {ex.Message}");
            return false;
        }
    }

    [RelayCommand]
    private async Task TestApiKeyConnectionAsync()
    {
        if (IsTestingApiKey)
        {
            return;
        }

        IsTestingApiKey = true;
        ApiKeyTestStatusText = $"Testing {Settings.SelectedProvider.ToDisplayName()} connection...";
        try
        {
            using var cts = CreateSafeOperationCts();
            var candidateKey = string.IsNullOrWhiteSpace(Settings.ApiKeyDraft) ? null : Settings.ApiKeyDraft.Trim();
            var result = await aiService.TestConnectionAsync(Settings.SelectedProvider, candidateKey, cts.Token);
            ApiKeyTestStatusText = result.Message;
            if (result.Success)
            {
                StatusMessage = result.Message;
            }
            else
            {
                ShowError(result.Message);
            }
        }
        catch (Exception ex)
        {
            ApiKeyTestStatusText = $"Connection check failed: {ExceptionMessage(ex)}";
            ShowError(ApiKeyTestStatusText);
        }
        finally
        {
            IsTestingApiKey = false;
        }
    }

    [RelayCommand]
    private async Task TestLlmEndpointAsync()
    {
        if (IsTestingApiKey)
        {
            return;
        }

        IsTestingApiKey = true;
        ApiKeyTestStatusText = "Testing LLM endpoint...";
        try
        {
            using var cts = CreateSafeOperationCts();
            using var handler = new LocalOnlyHttpMessageHandler(() => Settings.LocalOnlyMode);
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            var chat = new OpenAICompatibleChatProvider(client);
            var endpoint = Settings.SelectedTextProvider == TextAIProvider.OpenAICompatible
                ? Settings.CustomLlmEndpoint
                : "https://api.openai.com/v1";
            var apiKey = Settings.HasApiKey(AIProvider.OpenAI)
                ? new ProcessApiKeyEnvironment(secretProvider).ReadApiKey(AIProvider.OpenAI)
                : null;
            var result = await chat.TestEndpointAsync(endpoint, apiKey, cts.Token);
            ApiKeyTestStatusText = result.Message;
            if (result.Success)
            {
                StatusMessage = result.Message;
            }
            else
            {
                ShowError(result.Message);
            }
        }
        catch (Exception ex)
        {
            ApiKeyTestStatusText = $"LLM endpoint check failed: {ExceptionMessage(ex)}";
            ShowError(ApiKeyTestStatusText);
        }
        finally
        {
            IsTestingApiKey = false;
        }
    }

    [RelayCommand]
    private async Task RetryFailedTranscriptionAsync()
    {
        var recordingId = lastFailedTranscriptionRecordingId ?? SelectedRecording?.Id;
        var recording = recordingId is { } id
            ? Library.AllRecordings.FirstOrDefault(r => r.Id == id)
            : SelectedRecording;
        if (recording is null)
        {
            HasFailedTranscriptionRecovery = false;
            return;
        }

        DismissError();
        SelectedRecording = recording;
        await TranscribeSelectedAsync();
    }

    [RelayCommand]
    private async Task FallbackFailedToLocalWhisperAsync()
    {
        var recordingId = lastFailedTranscriptionRecordingId ?? SelectedRecording?.Id;
        var recording = recordingId is { } id
            ? Library.AllRecordings.FirstOrDefault(r => r.Id == id)
            : SelectedRecording;
        if (recording is null)
        {
            HasFailedTranscriptionRecovery = false;
            return;
        }

        Settings.SelectedProvider = AIProvider.LocalWhisper;
        DismissError();
        SelectedRecording = recording;
        StatusMessage = "Switched to Local Whisper — retrying transcription offline.";
        await TranscribeSelectedAsync();
    }

    [RelayCommand]
    private async Task SuggestSmartTitleForSelectedAsync()
    {
        var recording = SelectedRecording;
        if (recording is null || IsSuggestingTitle)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(TranscriptText))
        {
            ShowError("Transcribe this recording first before generating a smart title.");
            return;
        }

        IsSuggestingTitle = true;
        StatusMessage = "Generating smart meeting title...";
        try
        {
            await TryAutoTitleRecordingAsync(recording, forceRename: true);
        }
        finally
        {
            IsSuggestingTitle = false;
        }
    }

    private async Task TryAutoTitleRecordingAsync(RecordingItem recording, bool forceRename = false)
    {
        try
        {
            var transcript = SelectedRecording?.Id == recording.Id && !string.IsNullOrWhiteSpace(TranscriptText)
                ? TranscriptText
                : (File.Exists(recording.TranscriptPath) ? File.ReadAllText(recording.TranscriptPath) : "");
            if (string.IsNullOrWhiteSpace(transcript))
            {
                return;
            }

            using var cts = CreateSafeOperationCts();
            string suggested;
            if (!Settings.LocalOnlyMode && HasSummaryProviderReady)
            {
                using var handler = new LocalOnlyHttpMessageHandler(() => Settings.LocalOnlyMode);
                using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
                var chat = new OpenAICompatibleChatProvider(client);
                var endpoint = Settings.SelectedTextProvider == TextAIProvider.OpenAICompatible
                    ? Settings.CustomLlmEndpoint
                    : "https://api.openai.com/v1";
                var model = Settings.SelectedTextProvider == TextAIProvider.OpenAICompatible
                    ? Settings.CustomLlmModel
                    : Environment.GetEnvironmentVariable("OPENAI_SUMMARY_MODEL") ?? "gpt-4.1-mini";
                var apiKey = Settings.HasApiKey(AIProvider.OpenAI)
                    ? new ProcessApiKeyEnvironment(secretProvider).ReadApiKey(AIProvider.OpenAI)
                    : null;
                var vocabularyContext = VocabularyPromptBuilder.BuildLlmVocabularyContext(Settings.CustomVocabulary);
                suggested = await chat.SuggestSmartTitleAsync(transcript, endpoint, model, apiKey, cts.Token, vocabularyContext);
            }
            else
            {
                suggested = OpenAICompatibleChatProvider.SuggestHeuristicTitle(transcript);
            }

            var cleanTitle = string.IsNullOrWhiteSpace(suggested) ? "" : FileNameSanitizer.SanitizedBaseName(suggested);
            if (string.IsNullOrWhiteSpace(cleanTitle) ||
                string.Equals(cleanTitle, recording.DisplayName, StringComparison.OrdinalIgnoreCase))
            {
                if (forceRename)
                {
                    StatusMessage = "Could not suggest a cleaner title from the transcript.";
                }

                return;
            }

            var current = Library.AllRecordings.FirstOrDefault(r => r.Id == recording.Id) ?? recording;
            var renamed = library.Rename(current, cleanTitle);
            await Library.RefreshAsync(cts.Token);
            if (SelectedRecording?.Id == recording.Id)
            {
                SelectedRecording = Library.AllRecordings.FirstOrDefault(r => r.Id == renamed.Id) ?? renamed;
            }

            StatusMessage = $"Auto-titled recording: {renamed.DisplayName}";
        }
        catch (Exception ex)
        {
            if (forceRename)
            {
                ShowError($"Smart auto-title failed: {ExceptionMessage(ex)}");
            }
        }
    }

    private static bool IsGenericMeetingTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return true;
        }

        var trimmed = title.Trim();
        return trimmed.StartsWith("Meeting ", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("Recording ", StringComparison.OrdinalIgnoreCase);
    }

    [RelayCommand]
    private async Task SyncCalendarAsync()
    {
        if (string.IsNullOrWhiteSpace(Settings.CalendarIcsSource))
        {
            CalendarStatusText = "Enter a local .ics file path or HTTPS/webcal calendar URL first.";
            ActiveCalendarEventText = "";
            return;
        }

        CalendarStatusText = "Syncing calendar feed...";
        try
        {
            using var cts = CreateSafeOperationCts();
            var events = await calendarService.LoadEventsAsync(Settings.CalendarIcsSource, forceRefresh: true, cts.Token);
            var active = IcsCalendarService.SelectActiveOrUpcoming(events, DateTimeOffset.Now, leadWindowMinutes: 60);
            if (active is not null)
            {
                ActiveCalendarEventText = $"{active.Summary} ({active.Start:HH:mm}–{active.End:HH:mm})";
                CalendarStatusText = $"Synced {events.Count} event(s). Next/active: {ActiveCalendarEventText}";
            }
            else
            {
                ActiveCalendarEventText = "";
                CalendarStatusText = $"Synced {events.Count} event(s). No meeting in the next 60 minutes.";
            }

            StatusMessage = CalendarStatusText;
        }
        catch (Exception ex)
        {
            CalendarStatusText = $"Calendar sync failed: {ExceptionMessage(ex)}";
            ActiveCalendarEventText = "";
            ShowError(CalendarStatusText);
        }
    }

    [RelayCommand]
    private async Task CheckForAppUpdatesAsync()
    {
        if (IsCheckingUpdates)
        {
            return;
        }

        IsCheckingUpdates = true;
        UpdateStatusText = "Checking GitHub Releases for updates...";
        try
        {
            using var cts = CreateSafeOperationCts();
            var currentVer = Settings.ProductVersion.Replace("Version ", "", StringComparison.OrdinalIgnoreCase).Trim();
            var result = await updateService.CheckForUpdatesAsync(currentVer, cts.Token);
            IsUpdateAvailable = result.UpdateAvailable;
            LatestUpdateVersion = result.LatestVersion;
            LatestUpdateUrl = result.DownloadUrl ?? result.ReleaseUrl;
            LatestUpdateNotes = result.ReleaseNotes;
            UpdateStatusText = result.StatusMessage;
            StatusMessage = result.StatusMessage;
        }
        catch (Exception ex)
        {
            UpdateStatusText = $"Update check failed: {ExceptionMessage(ex)}";
        }
        finally
        {
            IsCheckingUpdates = false;
        }
    }

    [RelayCommand]
    private void OpenLatestUpdate()
    {
        var url = string.IsNullOrWhiteSpace(LatestUpdateUrl)
            ? $"https://github.com/{GitHubReleaseUpdateService.DefaultRepository}/releases/latest"
            : LatestUpdateUrl;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    private CancellationTokenSource CreateSafeOperationCts()
    {
        try
        {
            return CancellationTokenSource.CreateLinkedTokenSource(lifetimeCancellation.Token);
        }
        catch (ObjectDisposedException)
        {
            var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            return cancelled;
        }
    }

    [RelayCommand]
    private void SaveSelectedRecordingNotes()
    {
        var recording = SelectedRecording;
        if (recording is null)
        {
            return;
        }

        try
        {
            var trimmed = SelectedRecordingNotes?.Trim();
            recording.Metadata.ManualNotes = string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
            _ = library.UpdateMetadata(recording);
            RefreshNoteDerivedMetadata(recording);
            StatusMessage = "Saved hybrid meeting notes.";
        }
        catch (Exception ex)
        {
            ShowError($"Could not save meeting notes: {ex.Message}");
        }
    }

    // ─── v6.0 Powerful Local-First AI Note Taker ────────────────────────────────

    [RelayCommand]
    private async Task CreateNewNoteAsync()
    {
        if (!IsLibraryAvailable || IsRecording || IsBusy)
        {
            return;
        }

        try
        {
            var folder = Library.IsAllFoldersSelected ? null : Library.SelectedFolderFilter;
            var title = $"Note {DateTime.Now:yyyy-MM-dd HH.mm}";
            var created = library.CreateStandaloneNote(
                title,
                folder,
                $"# {title}\n\n- [ ] ");
            await Library.RefreshAsync(lifetimeCancellation.Token);
            SelectedRecording = Library.Recordings.FirstOrDefault(r => r.Id == created.Id) ?? created;
            OpenNotesTabRequested?.Invoke(this, EventArgs.Empty);
            StatusMessage = $"Created new note: {created.DisplayName}";
        }
        catch (Exception ex)
        {
            ShowError($"Could not create note: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task RecordIntoSelectedNoteAsync()
    {
        var note = SelectedRecording;
        if (note is null || !note.IsNoteOnly || IsRecording || IsBusy)
        {
            return;
        }

        SaveSelectedRecordingNotes();
        pendingAttachNoteId = note.Id;
        LiveScratchpadText = SelectedRecordingNotes ?? note.Metadata.ManualNotes ?? "";
        StatusMessage = $"Recording audio into note: {note.DisplayName}";
        await ToggleRecordingAsync();
    }

    public async Task<RecordingItem?> QuickCaptureNoteAsync(
        string noteText,
        string? folderName = null,
        string? tagsCsv = null,
        bool appendToDailyNote = true)
    {
        var trimmed = noteText?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return null;
        }

        var normalizedFolder = string.IsNullOrWhiteSpace(folderName) ||
            string.Equals(folderName, NoteMarkdownHelper.AllFoldersFilter, StringComparison.OrdinalIgnoreCase)
            ? null
            : folderName.Trim();
        var tags = string.IsNullOrWhiteSpace(tagsCsv)
            ? null
            : tagsCsv.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(t => t.TrimStart('#'))
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

        try
        {
            RecordingItem saved;
            if (appendToDailyNote)
            {
                saved = library.AppendToDailyNote(trimmed, DateTimeOffset.Now, normalizedFolder, tags);
            }
            else
            {
                var firstLine = trimmed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim().TrimStart('#', '-', '*', ' ') ?? "";
                var title = string.IsNullOrWhiteSpace(firstLine)
                    ? $"Quick Note {DateTime.Now:yyyy-MM-dd HH.mm}"
                    : (firstLine.Length > 48 ? firstLine[..48].Trim() : firstLine);
                saved = library.CreateStandaloneNote(title, normalizedFolder, trimmed, tags);
            }

            await Library.RefreshAsync(lifetimeCancellation.Token);
            SelectedRecording = Library.Recordings.FirstOrDefault(r => r.Id == saved.Id) ?? saved;
            StatusMessage = appendToDailyNote
                ? $"Appended quick note to {saved.DisplayName}"
                : $"Saved quick note: {saved.DisplayName}";
            return saved;
        }
        catch (Exception ex)
        {
            ShowError($"Quick note capture failed: {ex.Message}");
            return null;
        }
    }

    [RelayCommand]
    private async Task TogglePinSelectedAsync()
    {
        var recording = SelectedRecording;
        if (recording is null)
        {
            return;
        }

        try
        {
            recording.Metadata.IsPinned = !recording.Metadata.IsPinned;
            _ = library.UpdateMetadata(recording);
            IsSelectedRecordingPinned = recording.Metadata.IsPinned;
            var id = recording.Id;
            await Library.RefreshAsync(lifetimeCancellation.Token);
            SelectedRecording = Library.Recordings.FirstOrDefault(r => r.Id == id) ?? SelectedRecording;
            StatusMessage = IsSelectedRecordingPinned
                ? $"Pinned '{recording.DisplayName}' to top."
                : $"Unpinned '{recording.DisplayName}'.";
        }
        catch (Exception ex)
        {
            ShowError($"Could not toggle pin: {ex.Message}");
        }
    }

    [RelayCommand]
    private void RequestMoveFolder()
    {
        if (SelectedRecording is { } recording)
        {
            MoveFolderRequested?.Invoke(this, recording);
        }
    }

    public async Task MoveSelectedToFolderAsync(string? folderName)
    {
        var recording = SelectedRecording;
        if (recording is null)
        {
            return;
        }

        try
        {
            var normalized = string.IsNullOrWhiteSpace(folderName) ||
                string.Equals(folderName.Trim(), NoteMarkdownHelper.AllFoldersFilter, StringComparison.OrdinalIgnoreCase)
                ? null
                : folderName.Trim();
            recording.Metadata.FolderName = normalized;
            _ = library.UpdateMetadata(recording);
            var id = recording.Id;
            await Library.RefreshAsync(lifetimeCancellation.Token);
            SelectedRecording = Library.Recordings.FirstOrDefault(r => r.Id == id) ?? SelectedRecording;
            StatusMessage = normalized is null
                ? $"Removed '{recording.DisplayName}' from folder."
                : $"Moved '{recording.DisplayName}' to folder '{normalized}'.";
        }
        catch (Exception ex)
        {
            ShowError($"Could not move note to folder: {ex.Message}");
        }
    }

    [RelayCommand]
    private void ToggleZenFocusMode()
    {
        IsZenFocusMode = !IsZenFocusMode;
    }

    [RelayCommand]
    private void ToggleNoteSplitView()
    {
        IsNoteSplitViewEnabled = !IsNoteSplitViewEnabled;
    }

    [RelayCommand]
    private void JumpToNoteTimestamp(NoteTimestampAnchor? anchor)
    {
        if (anchor is null || SelectedRecording is null || !SelectedRecording.HasLocalAudio)
        {
            return;
        }

        Playback.PlaybackPositionSeconds = Math.Clamp(
            anchor.TimestampSeconds,
            0,
            Math.Max(0, Playback.SelectedRecordingDurationSeconds));
        if (!Playback.IsPlaying && Playback.TogglePlaybackCommand.CanExecute(null))
        {
            Playback.TogglePlaybackCommand.Execute(null);
        }

        StatusMessage = $"Jumped to note timestamp {anchor.DisplayLabel}.";
    }

    [RelayCommand]
    private void ToggleNoteCheckbox(NoteCheckboxItem? item)
    {
        if (item is null || SelectedRecording is null)
        {
            return;
        }

        SelectedRecordingNotes = NoteMarkdownHelper.ToggleCheckboxAtLine(SelectedRecordingNotes, item.LineIndex, !item.IsCompleted);
        SaveSelectedRecordingNotes();
    }

    [RelayCommand]
    private void OpenLinkedNote(LinkedNoteRef? link)
    {
        if (link is null)
        {
            return;
        }

        var visible = Library.Recordings.FirstOrDefault(r => r.Id == link.RecordingId);
        if (visible is not null)
        {
            SelectedRecording = visible;
            OpenNotesTabRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        var fromAll = Library.AllRecordings.FirstOrDefault(r => r.Id == link.RecordingId);
        if (fromAll is not null)
        {
            Library.SearchText = "";
            Library.SelectedQuickFilter = LibraryQuickFilter.All;
            Library.SelectedFolderFilter = NoteMarkdownHelper.AllFoldersFilter;
            SelectedRecording = fromAll;
            OpenNotesTabRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    [RelayCommand]
    private void OpenPreviousMeeting()
    {
        if (PreviousMeetingContext is not { } ctx)
        {
            return;
        }

        var target = Library.Recordings.FirstOrDefault(r => r.Id == ctx.PreviousRecordingId)
            ?? Library.AllRecordings.FirstOrDefault(r => r.Id == ctx.PreviousRecordingId);
        if (target is null)
        {
            return;
        }

        SelectedRecording = target;
        OpenNotesTabRequested?.Invoke(this, EventArgs.Empty);
        StatusMessage = $"Opened previous meeting: {target.DisplayName}";
    }

    public async Task<string?> TransformSelectedNoteAsync(string action, string? selectedFragment = null)
    {
        var recording = SelectedRecording;
        if (recording is null || IsTransformingNote)
        {
            return null;
        }

        var sourceText = !string.IsNullOrWhiteSpace(selectedFragment)
            ? selectedFragment
            : SelectedRecordingNotes;
        if (string.IsNullOrWhiteSpace(sourceText))
        {
            ShowError("Write some notes first before running an AI note action.");
            return null;
        }

        if (!HasSummaryProviderReady)
        {
            ShowError("Configure OpenAI or an OpenAI-compatible local LLM in Settings > AI & Privacy first.");
            return null;
        }

        IsTransformingNote = true;
        StatusMessage = $"Running AI note action ({action})...";
        try
        {
            using var cts = CreateSafeOperationCts();
            using var handler = new LocalOnlyHttpMessageHandler(() => Settings.LocalOnlyMode);
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(3) };
            var chat = new OpenAICompatibleChatProvider(client);
            var endpoint = Settings.SelectedTextProvider == TextAIProvider.OpenAICompatible
                ? Settings.CustomLlmEndpoint
                : "https://api.openai.com/v1";
            var model = Settings.SelectedTextProvider == TextAIProvider.OpenAICompatible
                ? Settings.CustomLlmModel
                : Environment.GetEnvironmentVariable("OPENAI_SUMMARY_MODEL") ?? "gpt-4.1-mini";
            var apiKey = Settings.HasApiKey(AIProvider.OpenAI)
                ? new ProcessApiKeyEnvironment(secretProvider).ReadApiKey(AIProvider.OpenAI)
                : null;
            var vocabularyContext = VocabularyPromptBuilder.BuildLlmVocabularyContext(Settings.CustomVocabulary);

            var transformed = await chat.TransformNoteTextAsync(
                sourceText,
                action,
                TranscriptText,
                endpoint,
                model,
                apiKey,
                vocabularyContext,
                cts.Token);

            if (string.IsNullOrWhiteSpace(transformed))
            {
                ShowError("AI returned an empty note transformation.");
                return null;
            }

            if (selectedFragment is null)
            {
                SelectedRecordingNotes = transformed;
                SaveSelectedRecordingNotes();
            }

            StatusMessage = "Applied AI note transformation.";
            return transformed;
        }
        catch (Exception ex)
        {
            ShowError($"AI note action failed: {ExceptionMessage(ex)}");
            return null;
        }
        finally
        {
            IsTransformingNote = false;
        }
    }

    [RelayCommand]
    private async Task SyncMarkdownVaultNowAsync()
    {
        if (IsVaultSyncBusy)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(Settings.ObsidianVaultPath))
        {
            VaultSyncStatusText = "Choose an Obsidian / Markdown Vault folder first.";
            ShowError(VaultSyncStatusText);
            return;
        }

        IsVaultSyncBusy = true;
        VaultSyncStatusText = "Running 2-way Markdown Vault sync...";
        try
        {
            var vaultPath = Settings.ObsidianVaultPath;
            var syncService = new MarkdownVaultSyncService();
            var result = await Task.Run(() => syncService.Sync(library, vaultPath), lifetimeCancellation.Token);
            await Library.RefreshAsync(lifetimeCancellation.Token);
            VaultSyncStatusText = result.SummaryMessage;
            StatusMessage = result.SummaryMessage;
        }
        catch (Exception ex)
        {
            VaultSyncStatusText = $"Vault sync failed: {ex.Message}";
            ShowError(VaultSyncStatusText);
        }
        finally
        {
            IsVaultSyncBusy = false;
        }
    }

    public IReadOnlyList<PersonDirectoryEntry> BuildPeopleDirectory() =>
        PeopleAndSeriesTracker.BuildPeopleDirectory(Library.AllRecordings, library);

    private void RefreshNoteDerivedMetadata(RecordingItem? recording)
    {
        var text = SelectedRecordingNotes ?? "";
        var anchors = NoteMarkdownHelper.ExtractTimestampAnchors(text);
        SelectedNoteTimestampAnchors = new ObservableCollection<NoteTimestampAnchor>(anchors);
        OnPropertyChanged(nameof(HasSelectedNoteTimestampAnchors));

        var checkboxes = NoteMarkdownHelper.ExtractCheckboxes(text);
        SelectedNoteCheckboxes = new ObservableCollection<NoteCheckboxItem>(checkboxes);
        OnPropertyChanged(nameof(HasSelectedNoteCheckboxes));

        RefreshNoteLinkIntelligence(recording);
    }

    private void RefreshNoteLinkIntelligence(RecordingItem? recording)
    {
        if (recording is null)
        {
            SelectedOutgoingLinks = [];
            SelectedBacklinks = [];
            OnPropertyChanged(nameof(HasSelectedOutgoingLinks));
            OnPropertyChanged(nameof(HasSelectedBacklinks));
            OnPropertyChanged(nameof(HasAnyLinkedNotes));
            return;
        }

        var all = Library.AllRecordings;
        recording.Metadata.ManualNotes = string.IsNullOrWhiteSpace(SelectedRecordingNotes) ? null : SelectedRecordingNotes;
        var outgoing = WikiLinkResolver.ResolveOutgoingLinks(recording, all, SummaryText, TranscriptText);
        var backlinks = WikiLinkResolver.FindBacklinks(
            recording,
            all,
            r => File.Exists(r.SummaryPath) ? ReadTextIfExists(r.SummaryPath) : "");

        SelectedOutgoingLinks = new ObservableCollection<LinkedNoteRef>(outgoing);
        SelectedBacklinks = new ObservableCollection<LinkedNoteRef>(backlinks);
        OnPropertyChanged(nameof(HasSelectedOutgoingLinks));
        OnPropertyChanged(nameof(HasSelectedBacklinks));
        OnPropertyChanged(nameof(HasAnyLinkedNotes));
    }

    private void RefreshPreviousMeetingContext(RecordingItem? recording)
    {
        if (recording is null)
        {
            PreviousMeetingContext = null;
            return;
        }

        try
        {
            PreviousMeetingContext = PeopleAndSeriesTracker.FindPreviousMeetingContext(
                recording,
                Library.AllRecordings);
        }
        catch
        {
            PreviousMeetingContext = null;
        }
    }

    [RelayCommand]
    private void CopySummaryForChat()
    {
        var recording = SelectedRecording;
        if (recording is null || (string.IsNullOrWhiteSpace(SummaryText) && string.IsNullOrWhiteSpace(SelectedRecordingNotes)))
        {
            StatusMessage = "Generate a summary or write notes first before copying for chat.";
            return;
        }

        try
        {
            var formatted = FollowUpFormatter.FormatForChat(
                recording.DisplayName,
                recording.StartedAt,
                SummaryText,
                SelectedRecordingNotes);
            System.Windows.Clipboard.SetText(formatted);
            StatusMessage = "Copied WhatsApp / Slack formatted recap to clipboard.";
        }
        catch (Exception ex)
        {
            ShowError($"Could not copy chat recap: {ex.Message}");
        }
    }

    [RelayCommand]
    private void OpenFollowUpEmailDraft()
    {
        var recording = SelectedRecording;
        if (recording is null || (string.IsNullOrWhiteSpace(SummaryText) && string.IsNullOrWhiteSpace(SelectedRecordingNotes)))
        {
            StatusMessage = "Generate a summary or write notes first before drafting an email.";
            return;
        }

        try
        {
            var mailto = FollowUpFormatter.BuildMailtoUri(
                recording.DisplayName,
                recording.StartedAt,
                SummaryText,
                SelectedRecordingNotes);
            Process.Start(new ProcessStartInfo(mailto) { UseShellExecute = true });
            StatusMessage = "Opened follow-up email draft.";
        }
        catch (Exception ex)
        {
            ShowError($"Could not open email draft: {ex.Message}");
        }
    }

    public void SaveSummaryWebhookSecret(string? secretValue)
    {
        var trimmed = secretValue?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            WebhookStatusText = "Enter a webhook secret or Bearer token before saving.";
            return;
        }

        Settings.WriteNamedSecret(SummaryWebhookSecretName, trimmed);
        WebhookStatusText = "Saved webhook secret in Windows Credential Manager.";
        StatusMessage = WebhookStatusText;
    }

    [RelayCommand]
    private void ForgetSummaryWebhookSecret()
    {
        Settings.DeleteNamedSecret(SummaryWebhookSecretName);
        WebhookStatusText = "Removed stored webhook secret.";
        StatusMessage = WebhookStatusText;
    }

    [RelayCommand]
    private async Task TestSummaryWebhookAsync()
    {
        if (IsWebhookBusy)
        {
            return;
        }

        IsWebhookBusy = true;
        WebhookStatusText = "Sending test webhook event...";
        try
        {
            using var cts = CreateSafeOperationCts();
            var secret = Settings.ReadNamedSecret(SummaryWebhookSecretName);
            var result = await summaryWebhookService.SendTestAsync(Settings.SummaryWebhookUrl, secret, cts.Token);
            WebhookStatusText = result.Message;
            if (result.Success)
            {
                StatusMessage = result.Message;
            }
            else
            {
                ShowError(result.Message);
            }
        }
        finally
        {
            IsWebhookBusy = false;
        }
    }

    [RelayCommand]
    private async Task SendSummaryWebhookNowAsync()
    {
        var recording = SelectedRecording;
        if (recording is null || IsWebhookBusy)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(SummaryText) && string.IsNullOrWhiteSpace(SelectedRecordingNotes))
        {
            ShowError("Generate a summary or add meeting notes before sending to webhook.");
            return;
        }

        await DeliverSummaryWebhookAsync(recording, SummaryText);
    }

    private async Task DeliverSummaryWebhookAsync(RecordingItem recording, string summaryMarkdown)
    {
        IsWebhookBusy = true;
        WebhookStatusText = "Sending meeting summary to webhook...";
        try
        {
            using var cts = CreateSafeOperationCts();
            var secret = Settings.ReadNamedSecret(SummaryWebhookSecretName);
            var result = await summaryWebhookService.SendRecordingSummaryAsync(
                Settings.SummaryWebhookUrl,
                secret,
                recording,
                summaryMarkdown,
                cts.Token);
            WebhookStatusText = result.Message;
            if (result.Success)
            {
                StatusMessage = result.Message;
            }
            else
            {
                ShowError(result.Message);
            }
        }
        finally
        {
            IsWebhookBusy = false;
        }
    }

    private bool HasApiKey(AIProvider provider) => Settings.HasApiKey(provider);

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
