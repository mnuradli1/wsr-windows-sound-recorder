using System.Collections.ObjectModel;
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
using WSR.Windows.Services;
using Forms = System.Windows.Forms;

namespace WSR.Windows.ViewModels;

public partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly IAudioRecorder recorder;
    private readonly IAIService aiService;
    private readonly IAudioDeviceCatalog deviceCatalog;
    private readonly AppSettingsStore settingsStore;
    private readonly WindowsCredentialStore credentialStore;
    private readonly DispatcherTimer elapsedTimer;
    private readonly DispatcherTimer playbackTimer;
    private readonly DispatcherTimer libraryRefreshTimer;
    private readonly DispatcherTimer errorBannerTimer;
    private readonly Stopwatch activeSegmentStopwatch = new();
    private readonly MediaPlayer mediaPlayer = new();
    private readonly List<string> completedSegmentPaths = [];
    private readonly SemaphoreSlim queueGate = new(1, 1);
    private readonly List<string> temporaryTranscriptionFiles = [];
    private AppSettings settings;
    private RecordingLibrary library;
    private RecordingSessionManifestStore sessionStore;
    private TranscriptionJobStore jobStore;
    private FileSystemWatcher? libraryWatcher;
    private RecordingSessionManifest? activeManifest;
    private string? activeSegmentPath;
    private DateTimeOffset activeSegmentStartedAt;
    private DateTimeOffset recordingStartedAt;
    private TimeSpan accumulatedActiveDuration = TimeSpan.Zero;
    private DateTimeOffset lastSignalAt = DateTimeOffset.UtcNow;
    private bool updatingPlaybackPosition;
    private bool processingQueue;

    [ObservableProperty]
    private ObservableCollection<RecordingItem> recordings = [];

    [ObservableProperty]
    private ObservableCollection<TranscriptSegment> transcriptSegments = [];

    [ObservableProperty]
    private ObservableCollection<TranscriptionJob> transcriptionJobs = [];

    [ObservableProperty]
    private ObservableCollection<AudioCaptureDevice> microphoneDevices = [];

    [ObservableProperty]
    private ObservableCollection<AudioCaptureDevice> systemDevices = [];

    [ObservableProperty]
    private ObservableCollection<double> waveformPeaks = [];

    [ObservableProperty]
    private ObservableCollection<double> liveWaveformPeaks = [];

    [ObservableProperty]
    private RecordingItem? selectedRecording;

    [ObservableProperty]
    private TranscriptionJob? selectedJob;

    [ObservableProperty]
    private AudioSource selectedSource = AudioSource.Microphone;

    [ObservableProperty]
    private AudioCaptureDevice? selectedMicrophoneDevice;

    [ObservableProperty]
    private AudioCaptureDevice? selectedSystemDevice;

    [ObservableProperty]
    private AIProvider selectedProvider = AIProvider.ElevenLabs;

    [ObservableProperty]
    private RecordingSortOption selectedSort = RecordingSortOption.NewestFirst;

    [ObservableProperty]
    private TranscriptExportFormat selectedExportFormat = TranscriptExportFormat.Markdown;

    [ObservableProperty]
    private AppThemePreference selectedTheme = AppThemePreference.System;

    [ObservableProperty]
    private string searchText = "";

    [ObservableProperty]
    private string statusMessage = "Ready";

    [ObservableProperty]
    private string queueStatusText = "Queue idle";

    [ObservableProperty]
    private string silenceStatusText = "Silence detection off";

    [ObservableProperty]
    private bool isRecording;

    [ObservableProperty]
    private bool isRecordingPaused;

    [ObservableProperty]
    private bool isBusy;

    [ObservableProperty]
    private bool isPlaying;

    [ObservableProperty]
    private bool isQueueRunning;

    [ObservableProperty]
    private bool enableSilenceDetection;

    [ObservableProperty]
    private bool rememberApiKeys;

    [ObservableProperty]
    private float microphoneLevel;

    [ObservableProperty]
    private float systemLevel;

    [ObservableProperty]
    private double playbackSpeed = 1;

    [ObservableProperty]
    private double playbackPositionSeconds;

    [ObservableProperty]
    private double trimStartSeconds;

    [ObservableProperty]
    private double trimEndSeconds;

    [ObservableProperty]
    private double aiProgress;

    [ObservableProperty]
    private string elapsedText = "00:00";

    [ObservableProperty]
    private string transcriptText = "";

    [ObservableProperty]
    private string summaryText = "";

    [ObservableProperty]
    private string renameDraft = "";

    [ObservableProperty]
    private string apiKeyDraft = "";

    [ObservableProperty]
    private string lastExportPath = "";

    [ObservableProperty]
    private string errorBannerText = "";

    private List<RecordingItem> allRecordings = [];

    public MainViewModel(IAudioRecorder recorder, IAIService aiService)
        : this(recorder, aiService, new WindowsAudioDeviceCatalog(), new AppSettingsStore(), new WindowsCredentialStore())
    {
    }

    public MainViewModel(
        IAudioRecorder recorder,
        IAIService aiService,
        IAudioDeviceCatalog deviceCatalog,
        AppSettingsStore settingsStore,
        WindowsCredentialStore credentialStore)
    {
        this.recorder = recorder;
        this.aiService = aiService;
        this.deviceCatalog = deviceCatalog;
        this.settingsStore = settingsStore;
        this.credentialStore = credentialStore;
        settings = settingsStore.Load();
        ThemeService.Apply(settings.ThemePreference);

        var folder = settings.RecordingsFolderPath;
        if (string.IsNullOrWhiteSpace(folder))
        {
            var music = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            folder = Path.Combine(string.IsNullOrWhiteSpace(music) ? home : music, "WSR Recordings");
            settings.RecordingsFolderPath = folder;
        }

        library = new RecordingLibrary(folder);
        sessionStore = new RecordingSessionManifestStore(folder);
        jobStore = new TranscriptionJobStore(folder);

        Sources = Enum.GetValues<AudioSource>();
        Providers = Enum.GetValues<AIProvider>();
        SortOptions = Enum.GetValues<RecordingSortOption>();
        ExportFormats = Enum.GetValues<TranscriptExportFormat>();
        ThemeOptions = Enum.GetValues<AppThemePreference>();
        PlaybackSpeeds = [0.75, 1, 1.25, 1.5, 2];

        SelectedSource = settings.SelectedSource;
        SelectedProvider = settings.Provider;
        SelectedSort = settings.RecordingSort;
        SelectedTheme = settings.ThemePreference;
        EnableSilenceDetection = settings.EnableSilenceDetection;
        RememberApiKeys = settings.RememberApiKeys;
        PlaybackSpeed = settings.PlaybackSpeed <= 0 ? 1 : settings.PlaybackSpeed;
        SilenceStatusText = EnableSilenceDetection ? "Listening for silence" : "Silence detection off";

        LoadDevices();
        LoadSavedCredentials();

        recorder.SourceLevelUpdated += OnSourceLevelUpdated;
        elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        elapsedTimer.Tick += (_, _) => UpdateElapsedText();
        playbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        playbackTimer.Tick += (_, _) => UpdatePlaybackPositionFromPlayer();
        libraryRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        libraryRefreshTimer.Tick += (_, _) =>
        {
            libraryRefreshTimer.Stop();
            LoadRecordings();
            LoadJobs();
        };
        errorBannerTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        errorBannerTimer.Tick += (_, _) =>
        {
            errorBannerTimer.Stop();
            ErrorBannerText = "";
        };
        mediaPlayer.MediaEnded += (_, _) =>
        {
            IsPlaying = false;
            playbackTimer.Stop();
            StatusMessage = "Playback finished";
            RefreshDerivedState();
        };

        LoadRecordings();
        LoadJobs();
        StartLibraryWatcher();
        SaveSettings();
    }

    public IReadOnlyList<AudioSource> Sources { get; }
    public IReadOnlyList<AIProvider> Providers { get; }
    public IReadOnlyList<RecordingSortOption> SortOptions { get; }
    public IReadOnlyList<TranscriptExportFormat> ExportFormats { get; }
    public IReadOnlyList<AppThemePreference> ThemeOptions { get; }
    public IReadOnlyList<double> PlaybackSpeeds { get; }
    public AppSettings Settings => settings;
    public string FolderPath => library.FolderPath;
    public string RecordingButtonText => IsRecording ? "Stop" : "Record";
    public string PauseButtonText => IsRecordingPaused ? "Resume" : "Pause";
    public System.Windows.Media.Brush RecordingButtonBrush => IsRecording
        ? ThemeBrush("RedPressedBrush")
        : ThemeBrush("RedBrush");
    public string StatusPillText => IsRecordingPaused ? "Paused" : IsRecording ? "Recording" : IsQueueRunning ? "AI Queue" : IsBusy ? "Working" : SelectedRecording is null ? "Ready" : "Saved";
    public System.Windows.Media.Brush StatusPillBackgroundBrush => StatusPillText switch
    {
        "Recording" => ThemeBrush("RedSoftBrush"),
        "Paused" => ThemeBrush("WarningSoftBrush"),
        "AI Queue" => ThemeBrush("AccentSoftBrush"),
        "Working" => ThemeBrush("AccentSoftBrush"),
        "Saved" => ThemeBrush("SuccessSoftBrush"),
        _ => ThemeBrush("PanelSurfaceBrush")
    };
    public System.Windows.Media.Brush StatusPillBorderBrush => StatusPillText switch
    {
        "Recording" => ThemeBrush("RedBorderBrush"),
        "Paused" => ThemeBrush("WarningBorderBrush"),
        "AI Queue" => ThemeBrush("AccentBorderBrush"),
        "Working" => ThemeBrush("AccentBorderBrush"),
        "Saved" => ThemeBrush("SuccessBorderBrush"),
        _ => ThemeBrush("BorderBrushMuted")
    };
    public System.Windows.Media.Brush StatusPillForegroundBrush => StatusPillText switch
    {
        "Recording" => ThemeBrush("RedTextBrush"),
        "Paused" => ThemeBrush("WarningTextBrush"),
        "AI Queue" => ThemeBrush("AccentTextBrush"),
        "Working" => ThemeBrush("AccentTextBrush"),
        "Saved" => ThemeBrush("SuccessTextBrush"),
        _ => ThemeBrush("TextSecondaryBrush")
    };
    public string SelectedRecordingTitle => SelectedRecording?.DisplayName ?? "No recording selected";
    public string SelectedRecordingPath => SelectedRecording?.AudioPath ?? "Record something or choose an item from history.";
    public string SelectedRecordingMeta => SelectedRecording is null
        ? "The next recording will be saved locally."
        : $"{SelectedRecording.Source.ToDisplayName()} | {FormatDuration(TimeSpan.FromSeconds(SelectedRecording.DurationSeconds))} | {SelectedRecording.StartedAt.LocalDateTime:MMM d, yyyy} {SelectedRecording.StartedAt.LocalDateTime:t}";
    public string SourceHintText => IsRecording
        ? IsRecordingPaused ? $"Paused: {SelectedSource.ToDisplayName()}" : $"Recording source: {SelectedSource.ToDisplayName()}"
        : $"Next recording: {SelectedSource.ToDisplayName()}";
    public string RecordingCountText => Recordings.Count == 1 ? "1 recording" : $"{Recordings.Count} recordings";
    public string PlayButtonText => IsPlaying ? "Pause" : "Play";
    public string TranscribeButtonText => IsQueueRunning ? "Queued" : SelectedRecording is not null && !HasApiKeyForSelectedProvider ? "Add AI Key" : "Transcribe";
    public string ApiKeyStatus => HasApiKeyForSelectedProvider ? $"{SelectedProvider.ToDisplayName()} key ready" : $"{SelectedProvider.ToDisplayName()} key missing";
    public string AiSettingsTitle => $"{SelectedProvider.ToDisplayName()} key";
    public string AiSettingsHelpText => HasApiKeyForSelectedProvider
        ? "Transcription is ready. Audio uploads only when you press Transcribe."
        : $"Add a {SelectedProvider.ToDisplayName()} key to enable Transcribe.";
    public string FolderReadinessText => Directory.Exists(library.FolderPath) ? "Folder ready" : "Folder will be created";
    public string AiReadinessText => HasApiKeyForSelectedProvider ? "AI ready" : "AI key missing";
    public System.Windows.Media.Brush AiReadinessBackgroundBrush => HasApiKeyForSelectedProvider
        ? ThemeBrush("SuccessSoftBrush")
        : ThemeBrush("WarningSoftBrush");
    public System.Windows.Media.Brush AiReadinessBorderBrush => HasApiKeyForSelectedProvider
        ? ThemeBrush("SuccessBorderBrush")
        : ThemeBrush("WarningBorderBrush");
    public System.Windows.Media.Brush AiReadinessForegroundBrush => HasApiKeyForSelectedProvider
        ? ThemeBrush("SuccessTextBrush")
        : ThemeBrush("WarningTextBrush");
    public string PrivacyBoundaryText => "Local until Transcribe";
    public string SelectedRecordingStatusText => SelectedRecording is null ? "No recording selected" : "Audio saved locally";
    public string SelectedRecordingActionHint => SelectedRecording is null
        ? "Record a new session or choose a recording from the local history."
        : HasApiKeyForSelectedProvider
            ? "Review locally first. Audio uploads only when you press Transcribe."
            : "Review locally first. Add an AI key when you are ready to transcribe.";
    public string TranscribeHelpText => SelectedRecording is null
        ? "Select a recording before transcribing."
        : IsBusy
            ? "Wait for the current task to finish."
            : !HasApiKeyForSelectedProvider
                ? $"Opens Settings to add a {SelectedProvider.ToDisplayName()} key."
                : HasActiveTrim
                    ? $"Uploads only {TrimRangeText.Replace("AI trim: ", "", StringComparison.Ordinal)}."
                    : "Uploads the selected recording only when clicked.";
    public string ExportDestinationText => SelectedRecording is null
        ? "Exports are saved next to the selected recording."
        : $"Exports save next to {Path.GetFileName(SelectedRecording.AudioPath)}.";
    public bool HasLastExport => !string.IsNullOrWhiteSpace(LastExportPath) && File.Exists(LastExportPath);
    public bool CanOpenLastExport => HasLastExport;
    public string LastExportFileText => HasLastExport
        ? $"Last export: {Path.GetFileName(LastExportPath)}"
        : "No export yet for this selection.";
    public string DeviceStatusText => SystemDevices.Count <= 1 && SelectedSource != AudioSource.Microphone
        ? "No active system output was found; Windows default may fail."
        : "Devices ready";
    public string PlaybackPositionText => $"{FormatDuration(TimeSpan.FromSeconds(PlaybackPositionSeconds))} / {FormatDuration(TimeSpan.FromSeconds(SelectedRecordingDurationSeconds))}";
    public string TrimRangeText => TrimEndSeconds > 0 && SelectedRecordingDurationSeconds > 0
        ? $"AI trim: {FormatDuration(TimeSpan.FromSeconds(TrimStartSeconds))} to {FormatDuration(TimeSpan.FromSeconds(TrimEndSeconds))}"
        : "AI trim: full recording";
    public double MeterOpacity => IsRecording ? 1 : 0.58;
    public double SelectedRecordingDurationSeconds => SelectedRecording?.DurationSeconds ?? 0;
    public bool HasApiKeyForSelectedProvider => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ApiKeyEnvironmentVariable(SelectedProvider)));
    public bool HasRecordings => Recordings.Count > 0;
    public bool HasSelectedRecording => SelectedRecording is not null;
    public bool HasTranscriptText => !string.IsNullOrWhiteSpace(TranscriptText);
    public bool HasSummaryText => !string.IsNullOrWhiteSpace(SummaryText);
    public bool HasTranscriptSegments => TranscriptSegments.Count > 0;
    public bool HasQueueJobs => TranscriptionJobs.Count > 0;
    public bool HasFailedJobs => TranscriptionJobs.Any(job => job.Status == TranscriptionJobStatus.Failed);
    public bool ShowQueueBanner => IsQueueRunning || HasFailedJobs;
    public bool HasErrorBanner => !string.IsNullOrWhiteSpace(ErrorBannerText);
    public bool HasLibraryFilter => !string.IsNullOrWhiteSpace(SearchText);
    public string ExportPreviewText => SelectedRecording is null || string.IsNullOrWhiteSpace(TranscriptText)
        ? ""
        : TranscriptExporter.PreviewText(SelectedRecording, TranscriptText, TranscriptSegments, SelectedExportFormat);
    public bool HasExportPreview => !string.IsNullOrWhiteSpace(ExportPreviewText);
    public bool HasActiveTrim => SelectedRecording is not null
        && (TrimStartSeconds > 0.01 || (TrimEndSeconds > 0 && TrimEndSeconds < SelectedRecordingDurationSeconds - 0.1));
    public bool CanSelectRecordings => !IsRecording && !IsBusy;
    public bool CanUseSelectedRecordingActions => HasSelectedRecording && !IsRecording && !IsBusy;
    public bool CanPauseRecording => IsRecording;
    public bool CanRename => CanUseSelectedRecordingActions && !string.IsNullOrWhiteSpace(RenameDraft);
    public bool CanPlaySelected => CanUseSelectedRecordingActions && SelectedRecording is not null && File.Exists(SelectedRecording.AudioPath);
    public bool CanTranscribe => CanUseSelectedRecordingActions;
    public bool CanSummarize => CanUseSelectedRecordingActions && !string.IsNullOrWhiteSpace(TranscriptText);
    public bool CanCopyTranscript => !string.IsNullOrWhiteSpace(TranscriptText);
    public bool CanCopySummary => !string.IsNullOrWhiteSpace(SummaryText);
    public bool CanExportTranscript => CanUseSelectedRecordingActions && (!string.IsNullOrWhiteSpace(TranscriptText) || TranscriptSegments.Count > 0);
    public bool CanSaveTranscript => CanUseSelectedRecordingActions;
    public string MicrophoneStatus => IsRecordingPaused ? "paused" : IsRecording && MicrophoneLevel < 0.02f ? "no signal" : IsRecording ? "signal detected" : "idle";
    public string SystemStatus => IsRecordingPaused ? "paused" : IsRecording && SystemLevel < 0.02f ? "no signal" : IsRecording ? "capturing audio" : "idle";

    partial void OnSelectedRecordingChanged(RecordingItem? value)
    {
        LoadSelectedSidecars();
        RenameDraft = value?.DisplayName ?? "";
        LastExportPath = "";
        StopPlayback();
        LoadWaveform();
        ResetTrimToSelection();
        RefreshDerivedState();
    }

    partial void OnSearchTextChanged(string value)
    {
        ApplyLibraryFilter();
        OnPropertyChanged(nameof(HasLibraryFilter));
    }

    partial void OnTranscriptSegmentsChanged(ObservableCollection<TranscriptSegment> value)
    {
        OnPropertyChanged(nameof(HasTranscriptSegments));
        OnPropertyChanged(nameof(CanExportTranscript));
        OnPropertyChanged(nameof(ExportPreviewText));
        OnPropertyChanged(nameof(HasExportPreview));
    }

    partial void OnSelectedExportFormatChanged(TranscriptExportFormat value)
    {
        OnPropertyChanged(nameof(ExportPreviewText));
        OnPropertyChanged(nameof(HasExportPreview));
    }

    partial void OnTranscriptionJobsChanged(ObservableCollection<TranscriptionJob> value)
    {
        OnPropertyChanged(nameof(HasQueueJobs));
        OnPropertyChanged(nameof(HasFailedJobs));
        OnPropertyChanged(nameof(ShowQueueBanner));
    }

    partial void OnSelectedSortChanged(RecordingSortOption value)
    {
        settings.RecordingSort = value;
        SaveSettings();
        ApplyLibraryFilter();
    }

    partial void OnSelectedThemeChanged(AppThemePreference value)
    {
        settings.ThemePreference = value;
        ThemeService.Apply(value);
        SaveSettings();
        RefreshDerivedState();
    }

    partial void OnIsBusyChanged(bool value) => RefreshDerivedState();
    partial void OnIsRecordingChanged(bool value) => RefreshDerivedState();
    partial void OnIsRecordingPausedChanged(bool value) => RefreshDerivedState();
    partial void OnIsQueueRunningChanged(bool value) => RefreshDerivedState();
    partial void OnTranscriptTextChanged(string value) => RefreshDerivedState();
    partial void OnSummaryTextChanged(string value) => RefreshDerivedState();

    partial void OnLastExportPathChanged(string value) => RefreshDerivedState();

    partial void OnErrorBannerTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasErrorBanner));
    }

    partial void OnRenameDraftChanged(string value)
    {
        OnPropertyChanged(nameof(CanRename));
    }

    partial void OnSelectedSourceChanged(AudioSource value)
    {
        settings.SelectedSource = value;
        SaveSettings();
        RefreshDerivedState();
    }

    partial void OnSelectedProviderChanged(AIProvider value)
    {
        settings.Provider = value;
        SaveSettings();
        RefreshDerivedState();
    }

    partial void OnSelectedMicrophoneDeviceChanged(AudioCaptureDevice? value)
    {
        settings.MicrophoneDeviceId = value?.Id;
        SaveSettings();
    }

    partial void OnSelectedSystemDeviceChanged(AudioCaptureDevice? value)
    {
        settings.SystemDeviceId = value?.Id;
        SaveSettings();
        OnPropertyChanged(nameof(DeviceStatusText));
    }

    partial void OnEnableSilenceDetectionChanged(bool value)
    {
        settings.EnableSilenceDetection = value;
        SilenceStatusText = value ? "Listening for silence" : "Silence detection off";
        SaveSettings();
    }

    partial void OnRememberApiKeysChanged(bool value)
    {
        settings.RememberApiKeys = value;
        SaveSettings();
    }

    partial void OnPlaybackSpeedChanged(double value)
    {
        if (value <= 0)
        {
            return;
        }

        mediaPlayer.SpeedRatio = value;
        settings.PlaybackSpeed = value;
        SaveSettings();
    }

    partial void OnPlaybackPositionSecondsChanged(double value)
    {
        if (updatingPlaybackPosition || SelectedRecording is null)
        {
            return;
        }

        mediaPlayer.Position = TimeSpan.FromSeconds(Math.Clamp(value, 0, SelectedRecordingDurationSeconds));
        RefreshDerivedState();
    }

    partial void OnTrimStartSecondsChanged(double value)
    {
        if (TrimEndSeconds > 0 && value > TrimEndSeconds)
        {
            TrimEndSeconds = value;
        }

        OnPropertyChanged(nameof(TrimRangeText));
        OnPropertyChanged(nameof(HasActiveTrim));
        OnPropertyChanged(nameof(TranscribeHelpText));
    }

    partial void OnTrimEndSecondsChanged(double value)
    {
        OnPropertyChanged(nameof(TrimRangeText));
        OnPropertyChanged(nameof(HasActiveTrim));
        OnPropertyChanged(nameof(TranscribeHelpText));
    }

    [RelayCommand]
    private async Task ToggleRecordingAsync()
    {
        if (IsBusy)
        {
            return;
        }

        if (IsRecording)
        {
            await StopRecordingSessionAsync();
        }
        else
        {
            await StartRecordingSessionAsync();
        }
    }

    [RelayCommand]
    private async Task PauseResumeRecordingAsync()
    {
        if (!IsRecording || IsBusy)
        {
            return;
        }

        if (IsRecordingPaused)
        {
            await StartActiveSegmentAsync();
            IsRecordingPaused = false;
            elapsedTimer.Start();
            StatusMessage = "Recording resumed";
        }
        else
        {
            await FinishActiveSegmentAsync(RecordingPauseReason.Manual);
            IsRecordingPaused = true;
            elapsedTimer.Stop();
            MicrophoneLevel = 0;
            SystemLevel = 0;
            StatusMessage = "Recording paused";
        }
    }

    [RelayCommand]
    private void Refresh()
    {
        LoadRecordings();
        LoadJobs();
        StatusMessage = "History refreshed";
    }

    [RelayCommand]
    private void ChooseRecordingsFolder()
    {
        using var dialog = new Forms.FolderBrowserDialog
        {
            Description = "Choose where WSR saves recordings",
            UseDescriptionForTitle = true,
            SelectedPath = library.FolderPath
        };

        if (dialog.ShowDialog() != Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath))
        {
            return;
        }

        settings.RecordingsFolderPath = dialog.SelectedPath;
        SaveSettings();
        library = new RecordingLibrary(dialog.SelectedPath);
        sessionStore = new RecordingSessionManifestStore(dialog.SelectedPath);
        jobStore = new TranscriptionJobStore(dialog.SelectedPath);
        StartLibraryWatcher();
        LoadRecordings();
        LoadJobs();
        RefreshDerivedState();
        StatusMessage = "Recordings folder changed";
    }

    [RelayCommand]
    private void ApplySessionKey()
    {
        var normalized = ApiKeyDraft.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            StatusMessage = $"Paste a {SelectedProvider.ToDisplayName()} key first.";
            return;
        }

        Environment.SetEnvironmentVariable(ApiKeyEnvironmentVariable(SelectedProvider), normalized);
        if (RememberApiKeys)
        {
            credentialStore.WriteApiKey(SelectedProvider, normalized);
        }

        ApiKeyDraft = "";
        RefreshDerivedState();
        StatusMessage = $"{SelectedProvider.ToDisplayName()} key loaded";
    }

    [RelayCommand]
    private void ForgetSelectedProviderKey()
    {
        credentialStore.DeleteApiKey(SelectedProvider);
        Environment.SetEnvironmentVariable(ApiKeyEnvironmentVariable(SelectedProvider), null);
        RefreshDerivedState();
        StatusMessage = $"{SelectedProvider.ToDisplayName()} key removed";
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
            StatusMessage = $"Add a {SelectedProvider.ToDisplayName()} key to transcribe.";
            return;
        }

        QueueTranscription(recording, replacingExistingTranscript: File.Exists(recording.TranscriptPath));
        await ProcessQueueAsync();
    }

    [RelayCommand]
    private async Task RetryJobAsync(TranscriptionJob? job)
    {
        if (job is null)
        {
            job = TranscriptionJobs.FirstOrDefault(item => item.Status == TranscriptionJobStatus.Failed);
        }

        if (job is null)
        {
            StatusMessage = "No failed job selected.";
            return;
        }

        var recording = allRecordings.FirstOrDefault(item => item.Id == job.RecordingID);
        if (recording is null)
        {
            StatusMessage = "Recording for retry was not found.";
            return;
        }

        QueueTranscription(
            recording,
            replacingExistingTranscript: File.Exists(recording.TranscriptPath),
            job.AttemptCount,
            job.TrimStartSeconds,
            job.TrimEndSeconds);
        await ProcessQueueAsync();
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
            StatusMessage = "Transcript is empty.";
            return;
        }

        IsBusy = true;
        StatusMessage = "Summarizing";
        try
        {
            var response = await aiService.SummarizeAsync(transcript);
            library.WriteSummary(response.Markdown, recording);
            if (SelectedRecording?.Id == recording.Id)
            {
                SummaryText = response.Markdown;
            }
            StatusMessage = "Summary ready";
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
        if (SelectedRecording is null)
        {
            return;
        }

        library.WriteTranscript(TranscriptText, SelectedRecording);
        if (TranscriptSegments.Count > 0)
        {
            library.WriteTranscriptSegments(TranscriptSegments, SelectedRecording);
        }

        StatusMessage = "Transcript saved";
        LoadRecordings();
    }

    [RelayCommand]
    private void ExportTranscript()
    {
        if (SelectedRecording is null)
        {
            return;
        }

        try
        {
            var path = TranscriptExporter.Export(SelectedRecording, TranscriptText, TranscriptSegments, SelectedExportFormat);
            LastExportPath = path;
            StatusMessage = $"Exported {Path.GetFileName(path)}";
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
            StatusMessage = "No export file found.";
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = LastExportPath,
            UseShellExecute = true
        });
        StatusMessage = "Opened export";
    }

    [RelayCommand]
    private void OpenLastExportFolder()
    {
        if (!HasLastExport)
        {
            StatusMessage = "No export file found.";
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"/select,\"{LastExportPath}\"",
            UseShellExecute = true
        });
        StatusMessage = "Opened export in Explorer";
    }

    [RelayCommand]
    private void ResetTrim()
    {
        ResetTrimToSelection();
        StatusMessage = "Trim reset";
    }

    [RelayCommand]
    private void SaveTrimmedCopy()
    {
        if (SelectedRecording is null)
        {
            return;
        }

        try
        {
            var outputPath = Path.Combine(SelectedRecording.FolderPath, $"{SelectedRecording.DisplayName}.trimmed.wav");
            WaveAudioTools.TrimToWave(SelectedRecording.AudioPath, outputPath, TrimStartSeconds, TrimEndSeconds);
            StatusMessage = $"Saved {Path.GetFileName(outputPath)}";
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    [RelayCommand]
    private void JumpToSegment(TranscriptSegment? segment)
    {
        if (segment?.StartTime is null)
        {
            return;
        }

        PlaybackPositionSeconds = Math.Clamp(segment.StartTime.Value, 0, SelectedRecordingDurationSeconds);
        mediaPlayer.Position = TimeSpan.FromSeconds(PlaybackPositionSeconds);
        StatusMessage = $"Jumped to {FormatDuration(TimeSpan.FromSeconds(PlaybackPositionSeconds))}";
    }

    [RelayCommand]
    private void CopyTranscript()
    {
        CopyToClipboard(TranscriptText, "Transcript copied", "Transcript is empty.");
    }

    [RelayCommand]
    private void CopySummary()
    {
        CopyToClipboard(SummaryText, "Summary copied", "Summary is empty.");
    }

    [RelayCommand]
    private void CopyRecordingPath(RecordingItem? recording)
    {
        recording ??= SelectedRecording;
        CopyToClipboard(recording?.AudioPath ?? "", "Recording path copied", "No recording selected.");
    }

    [RelayCommand]
    private void ApplyRename()
    {
        if (SelectedRecording is null || string.IsNullOrWhiteSpace(RenameDraft))
        {
            return;
        }

        try
        {
            var renamed = library.Rename(SelectedRecording, RenameDraft);
            LoadRecordings();
            SelectedRecording = Recordings.FirstOrDefault(item => item.Id == renamed.Id) ?? renamed;
            StatusMessage = $"Renamed to {renamed.DisplayName}";
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    [RelayCommand]
    private void DeleteSelected()
    {
        DeleteRecording(SelectedRecording);
    }

    [RelayCommand]
    private void DeleteRecording(RecordingItem? recording)
    {
        if (recording is null)
        {
            return;
        }

        try
        {
            var result = System.Windows.MessageBox.Show(
                $"Delete \"{recording.DisplayName}\" and its transcript/summary files from this PC?\n\nThis cannot be undone.",
                "Delete recording?",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning,
                System.Windows.MessageBoxResult.No);
            if (result != System.Windows.MessageBoxResult.Yes)
            {
                StatusMessage = "Delete cancelled";
                return;
            }

            StopPlayback();
            library.Delete(recording);
            jobStore.Delete(recording.Id);
            if (SelectedRecording?.Id == recording.Id)
            {
                SelectedRecording = null;
                TranscriptText = "";
                SummaryText = "";
            }

            LoadRecordings();
            LoadJobs();
            StatusMessage = "Recording deleted";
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
        StatusMessage = "Opened recordings folder";
    }

    [RelayCommand]
    private void OpenRecordingInExplorer(RecordingItem? recording)
    {
        recording ??= SelectedRecording;
        if (recording is null)
        {
            StatusMessage = "No recording selected.";
            return;
        }

        if (SelectedRecording?.Id != recording.Id)
        {
            SelectedRecording = Recordings.FirstOrDefault(item => item.Id == recording.Id) ?? recording;
        }

        var folder = GetExistingRecordingFolder(recording);
        if (folder is null)
        {
            StatusMessage = "Recording folder was not found.";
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
            StatusMessage = "Opened recording in Explorer";
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = folder,
            UseShellExecute = true
        });
        StatusMessage = "Opened recording folder";
    }

    [RelayCommand]
    private void TogglePlayback()
    {
        if (SelectedRecording is null || !File.Exists(SelectedRecording.AudioPath))
        {
            StatusMessage = "No playable recording selected.";
            return;
        }

        if (IsPlaying)
        {
            mediaPlayer.Pause();
            IsPlaying = false;
            playbackTimer.Stop();
            StatusMessage = "Playback paused";
            RefreshDerivedState();
            return;
        }

        mediaPlayer.Open(new Uri(SelectedRecording.AudioPath));
        mediaPlayer.Position = TimeSpan.FromSeconds(Math.Clamp(PlaybackPositionSeconds, 0, SelectedRecordingDurationSeconds));
        mediaPlayer.SpeedRatio = PlaybackSpeed;
        mediaPlayer.Play();
        IsPlaying = true;
        playbackTimer.Start();
        StatusMessage = $"Playing {SelectedRecording.DisplayName}";
        RefreshDerivedState();
    }

    public void SaveWindowBounds(double width, double height)
    {
        if (width > 0)
        {
            settings.WindowWidth = width;
        }

        if (height > 0)
        {
            settings.WindowHeight = height;
        }

        SaveSettings();
    }

    private async Task StartRecordingSessionAsync()
    {
        try
        {
            Directory.CreateDirectory(library.FolderPath);
            completedSegmentPaths.Clear();
            accumulatedActiveDuration = TimeSpan.Zero;
            recordingStartedAt = DateTimeOffset.UtcNow;
            activeSegmentStartedAt = recordingStartedAt;
            activeSegmentPath = null;
            activeManifest = new RecordingSessionManifest
            {
                Source = SelectedSource,
                RequestedName = DefaultMeetingName(recordingStartedAt),
                StartedAt = recordingStartedAt
            };
            activeSegmentStopwatch.Reset();
            LiveWaveformPeaks.Clear();
            IsRecording = true;
            IsRecordingPaused = false;
            lastSignalAt = DateTimeOffset.UtcNow;
            await StartActiveSegmentAsync();
            elapsedTimer.Start();
            StatusMessage = $"Recording {SelectedSource.ToDisplayName()}";
        }
        catch (Exception ex)
        {
            ResetRecordingState();
            ShowError(ex.Message);
        }
    }

    private async Task StartActiveSegmentAsync()
    {
        activeSegmentStartedAt = DateTimeOffset.UtcNow;
        activeSegmentPath = Path.Combine(library.FolderPath, $".segment-{SelectedSource.ToWireValue()}-{Guid.NewGuid():N}.wav");
        activeManifest?.StartActiveSegment(Path.GetFileName(activeSegmentPath), activeSegmentStartedAt);
        if (activeManifest is not null)
        {
            sessionStore.Save(activeManifest);
        }

        await recorder.StartAsync(SelectedSource, activeSegmentPath, CurrentCaptureOptions());
        activeSegmentStopwatch.Restart();
    }

    private async Task FinishActiveSegmentAsync(RecordingPauseReason reason)
    {
        if (activeSegmentPath is null)
        {
            return;
        }

        await recorder.StopAsync();
        activeSegmentStopwatch.Stop();
        accumulatedActiveDuration += activeSegmentStopwatch.Elapsed;
        if (File.Exists(activeSegmentPath))
        {
            completedSegmentPaths.Add(activeSegmentPath);
        }

        activeManifest?.FinishActiveSegment(DateTimeOffset.UtcNow, accumulatedActiveDuration.TotalSeconds, reason);
        if (activeManifest is not null)
        {
            sessionStore.Save(activeManifest);
        }

        activeSegmentPath = null;
        activeSegmentStopwatch.Reset();
    }

    private async Task StopRecordingSessionAsync()
    {
        try
        {
            if (!IsRecordingPaused)
            {
                await FinishActiveSegmentAsync(RecordingPauseReason.Manual);
            }

            elapsedTimer.Stop();
            var capturedPath = Path.Combine(library.FolderPath, $".merged-{Guid.NewGuid():N}.wav");
            WaveAudioTools.ConcatenateToWave(completedSegmentPaths, capturedPath);
            var duration = accumulatedActiveDuration.TotalSeconds;
            var recording = library.FinishRecording(
                capturedPath,
                DefaultMeetingName(recordingStartedAt),
                SelectedSource,
                recordingStartedAt,
                DateTimeOffset.UtcNow,
                duration,
                completedSegmentPaths.Count);

            foreach (var path in completedSegmentPaths)
            {
                DeleteIfExists(path);
            }

            if (activeManifest is not null)
            {
                sessionStore.Delete(activeManifest);
            }

            ResetRecordingState();
            LoadRecordings();
            SelectedRecording = Recordings.FirstOrDefault(item => item.Id == recording.Id) ?? recording;
            StatusMessage = "Recording saved";
        }
        catch (Exception ex)
        {
            ResetRecordingState();
            ShowError(ex.Message);
        }
    }

    private void LoadRecordings()
    {
        allRecordings = library.LoadRecordings().ToList();
        ApplyLibraryFilter();
        if (SelectedRecording is null || allRecordings.All(item => item.Id != SelectedRecording.Id))
        {
            SelectedRecording = Recordings.FirstOrDefault();
        }

        OnPropertyChanged(nameof(RecordingCountText));
        OnPropertyChanged(nameof(FolderReadinessText));
        RefreshDerivedState();
    }

    private void StartLibraryWatcher()
    {
        libraryWatcher?.Dispose();
        libraryWatcher = null;

        try
        {
            Directory.CreateDirectory(library.FolderPath);
            libraryWatcher = new FileSystemWatcher(library.FolderPath)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime
            };
            libraryWatcher.Created += OnLibraryFolderChanged;
            libraryWatcher.Changed += OnLibraryFolderChanged;
            libraryWatcher.Deleted += OnLibraryFolderChanged;
            libraryWatcher.Renamed += OnLibraryFolderChanged;
            libraryWatcher.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            StatusMessage = $"Auto-refresh unavailable: {ex.Message}";
        }
    }

    private void OnLibraryFolderChanged(object sender, FileSystemEventArgs e)
    {
        if (!ShouldRefreshLibraryForPath(e.FullPath))
        {
            return;
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        if (dispatcher.CheckAccess())
        {
            DebounceLibraryRefresh();
            return;
        }

        dispatcher.BeginInvoke(new Action(DebounceLibraryRefresh), DispatcherPriority.Background);
    }

    private void DebounceLibraryRefresh()
    {
        libraryRefreshTimer.Stop();
        libraryRefreshTimer.Start();
    }

    private static bool ShouldRefreshLibraryForPath(string path)
    {
        var fileName = Path.GetFileName(path);
        if (string.IsNullOrWhiteSpace(fileName) || fileName.StartsWith(".", StringComparison.Ordinal))
        {
            return false;
        }

        var extension = Path.GetExtension(path);
        return extension.Equals(".json", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".wav", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".txt", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".md", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".srt", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".vtt", StringComparison.OrdinalIgnoreCase);
    }

    private void ApplyLibraryFilter()
    {
        IEnumerable<RecordingItem> query = allRecordings;
        var search = SearchText.Trim();
        if (!string.IsNullOrWhiteSpace(search))
        {
            query = query.Where(item =>
                item.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                item.Source.ToDisplayName().Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        query = SelectedSort switch
        {
            RecordingSortOption.OldestFirst => query.OrderBy(item => item.StartedAt),
            RecordingSortOption.NameAscending => query.OrderBy(item => item.DisplayName),
            RecordingSortOption.NameDescending => query.OrderByDescending(item => item.DisplayName),
            RecordingSortOption.DurationLongest => query.OrderByDescending(item => item.DurationSeconds),
            RecordingSortOption.DurationShortest => query.OrderBy(item => item.DurationSeconds),
            _ => query.OrderByDescending(item => item.StartedAt)
        };

        Recordings = new ObservableCollection<RecordingItem>(query);
        OnPropertyChanged(nameof(RecordingCountText));
        OnPropertyChanged(nameof(HasRecordings));
    }

    private void LoadSelectedSidecars()
    {
        if (SelectedRecording is null)
        {
            TranscriptText = "";
            SummaryText = "";
            TranscriptSegments = [];
            return;
        }

        TranscriptText = ReadTextIfExists(SelectedRecording.TranscriptPath);
        SummaryText = ReadTextIfExists(SelectedRecording.SummaryPath);
        TranscriptSegments = new ObservableCollection<TranscriptSegment>(library.LoadTranscriptSegments(SelectedRecording));
    }

    private void LoadJobs()
    {
        TranscriptionJobs = new ObservableCollection<TranscriptionJob>(jobStore.LoadAll().Take(12));
        SelectedJob ??= TranscriptionJobs.FirstOrDefault();
        QueueStatusText = TranscriptionJobs.FirstOrDefault() is { } job
            ? $"{job.Status}: {job.RecordingName}"
            : "Queue idle";
    }

    private void LoadDevices()
    {
        try
        {
            MicrophoneDevices = new ObservableCollection<AudioCaptureDevice>(deviceCatalog.GetMicrophones());
            SystemDevices = new ObservableCollection<AudioCaptureDevice>(deviceCatalog.GetSystemOutputs());
            SelectedMicrophoneDevice = MicrophoneDevices.FirstOrDefault(item => item.Id == settings.MicrophoneDeviceId) ?? MicrophoneDevices.FirstOrDefault();
            SelectedSystemDevice = SystemDevices.FirstOrDefault(item => item.Id == settings.SystemDeviceId) ?? SystemDevices.FirstOrDefault();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not read audio devices: {ex.Message}";
        }
    }

    private void LoadWaveform()
    {
        if (SelectedRecording is null || !File.Exists(SelectedRecording.AudioPath))
        {
            WaveformPeaks = [];
            return;
        }

        try
        {
            WaveformPeaks = new ObservableCollection<double>(WaveformAnalyzer.ReadPeaks(SelectedRecording.AudioPath));
        }
        catch
        {
            WaveformPeaks = [];
        }
    }

    private void LoadSavedCredentials()
    {
        if (!RememberApiKeys)
        {
            return;
        }

        foreach (var provider in Providers)
        {
            var key = credentialStore.ReadApiKey(provider);
            if (!string.IsNullOrWhiteSpace(key))
            {
                Environment.SetEnvironmentVariable(ApiKeyEnvironmentVariable(provider), key);
            }
        }
    }

    private void QueueTranscription(
        RecordingItem recording,
        bool replacingExistingTranscript,
        int previousAttemptCount = 0,
        double? trimStartSeconds = null,
        double? trimEndSeconds = null)
    {
        var job = TranscriptionJob.Queue(
            recording,
            SelectedProvider,
            replacingExistingTranscript,
            previousAttemptCount,
            trimStartSeconds ?? TrimStartSeconds,
            trimEndSeconds ?? TrimEndSeconds);
        jobStore.Save(job);
        LoadJobs();
        StatusMessage = $"Queued {recording.DisplayName} ({FormatTranscriptionRange(recording, job)})";
    }

    private async Task ProcessQueueAsync()
    {
        if (processingQueue)
        {
            return;
        }

        await queueGate.WaitAsync();
        try
        {
            if (processingQueue)
            {
                return;
            }

            processingQueue = true;
            IsQueueRunning = true;
            AiProgress = 0;

            while (true)
            {
                var next = jobStore.LoadAll().FirstOrDefault(job => job.Status == TranscriptionJobStatus.Queued);
                if (next is null)
                {
                    break;
                }

                await RunTranscriptionJobAsync(next);
            }
        }
        finally
        {
            processingQueue = false;
            IsQueueRunning = false;
            AiProgress = 0;
            QueueStatusText = "Queue idle";
            LoadJobs();
            RefreshDerivedState();
            queueGate.Release();
        }
    }

    private async Task RunTranscriptionJobAsync(TranscriptionJob job)
    {
        var recording = allRecordings.FirstOrDefault(item => item.Id == job.RecordingID);
        if (recording is null)
        {
            job.MarkFailed("Recording was not found.");
            jobStore.Save(job);
            LoadJobs();
            return;
        }

        job.MarkRunning();
        jobStore.Save(job);
        SelectedJob = job;
        QueueStatusText = $"Uploading {recording.DisplayName}";
        AiProgress = 0.25;
        LoadJobs();

        string? audioPathForTranscription = null;
        try
        {
            audioPathForTranscription = PrepareTranscriptionAudioPath(recording, job);
            QueueStatusText = $"Transcribing {recording.DisplayName}";
            AiProgress = 0.65;
            var response = await aiService.TranscribeAsync(audioPathForTranscription, job.Provider);
            library.WriteTranscript(response.Text, recording);
            library.WriteTranscriptSegments(response.Segments, recording);
            job.MarkCompleted(Path.GetFileName(recording.TranscriptPath));
            jobStore.Save(job);
            AiProgress = 1;
            if (SelectedRecording?.Id == recording.Id)
            {
                TranscriptText = response.Text;
                TranscriptSegments = new ObservableCollection<TranscriptSegment>(response.Segments);
                SummaryText = ReadTextIfExists(recording.SummaryPath);
            }

            StatusMessage = "Transcript ready";
        }
        catch (Exception ex)
        {
            job.MarkFailed(ex.Message);
            jobStore.Save(job);
            ShowError(ex.Message);
        }
        finally
        {
            if (audioPathForTranscription is not null && temporaryTranscriptionFiles.Contains(audioPathForTranscription))
            {
                DeleteIfExists(audioPathForTranscription);
                temporaryTranscriptionFiles.Remove(audioPathForTranscription);
            }

            LoadJobs();
        }
    }

    private string PrepareTranscriptionAudioPath(RecordingItem recording, TranscriptionJob job)
    {
        var trimStart = Math.Clamp(job.TrimStartSeconds ?? 0, 0, recording.DurationSeconds);
        var trimEnd = Math.Clamp(job.TrimEndSeconds ?? recording.DurationSeconds, trimStart, recording.DurationSeconds);
        if (trimStart <= 0 && trimEnd >= recording.DurationSeconds - 0.1)
        {
            return recording.AudioPath;
        }

        var output = Path.Combine(Path.GetTempPath(), $"wsr-trim-{recording.Id:N}-{Guid.NewGuid():N}.wav");
        WaveAudioTools.TrimToWave(recording.AudioPath, output, trimStart, trimEnd);
        temporaryTranscriptionFiles.Add(output);
        return output;
    }

    private void OnSourceLevelUpdated(AudioSignalChannel channel, float level)
    {
        System.Windows.Application.Current.Dispatcher.Invoke(() =>
        {
            switch (channel)
            {
                case AudioSignalChannel.Microphone:
                    MicrophoneLevel = level;
                    OnPropertyChanged(nameof(MicrophoneStatus));
                    break;
                case AudioSignalChannel.System:
                    SystemLevel = level;
                    OnPropertyChanged(nameof(SystemStatus));
                    break;
            }

            UpdateSilenceStatus();
        });
    }

    private void UpdateSilenceStatus()
    {
        if (!EnableSilenceDetection || !IsRecording || IsRecordingPaused)
        {
            SilenceStatusText = EnableSilenceDetection ? "Listening for silence" : "Silence detection off";
            return;
        }

        var max = Math.Max(MicrophoneLevel, SystemLevel);
        if (max >= settings.SilenceThreshold)
        {
            lastSignalAt = DateTimeOffset.UtcNow;
            SilenceStatusText = "Signal active";
            return;
        }

        var quietFor = DateTimeOffset.UtcNow - lastSignalAt;
        SilenceStatusText = quietFor.TotalSeconds >= 5
            ? $"Silence detected ({quietFor.TotalSeconds:0}s)"
            : "Listening for silence";
    }

    private void UpdateElapsedText()
    {
        ElapsedText = FormatDuration(CurrentActiveDuration());
        UpdateSilenceStatus();
        UpdateLiveWaveform();
    }

    private void UpdateLiveWaveform()
    {
        if (!IsRecording || IsRecordingPaused)
        {
            return;
        }

        LiveWaveformPeaks.Add(Math.Clamp(Math.Max(MicrophoneLevel, SystemLevel), 0, 1));
        while (LiveWaveformPeaks.Count > 96)
        {
            LiveWaveformPeaks.RemoveAt(0);
        }
    }

    private TimeSpan CurrentActiveDuration()
    {
        return accumulatedActiveDuration + (IsRecording && !IsRecordingPaused ? activeSegmentStopwatch.Elapsed : TimeSpan.Zero);
    }

    private void UpdatePlaybackPositionFromPlayer()
    {
        updatingPlaybackPosition = true;
        PlaybackPositionSeconds = Math.Clamp(mediaPlayer.Position.TotalSeconds, 0, SelectedRecordingDurationSeconds);
        updatingPlaybackPosition = false;
        OnPropertyChanged(nameof(PlaybackPositionText));
    }

    private void ResetRecordingState()
    {
        _ = recorder.StopAsync();
        IsRecording = false;
        IsRecordingPaused = false;
        activeSegmentPath = null;
        activeManifest = null;
        completedSegmentPaths.Clear();
        accumulatedActiveDuration = TimeSpan.Zero;
        MicrophoneLevel = 0;
        SystemLevel = 0;
        activeSegmentStopwatch.Reset();
        elapsedTimer.Stop();
        ElapsedText = "00:00";
        RefreshDerivedState();
    }

    private void ResetTrimToSelection()
    {
        TrimStartSeconds = 0;
        TrimEndSeconds = Math.Max(0, SelectedRecordingDurationSeconds);
        PlaybackPositionSeconds = 0;
        RefreshDerivedState();
    }

    private void StopPlayback()
    {
        mediaPlayer.Stop();
        mediaPlayer.Close();
        playbackTimer.Stop();
        IsPlaying = false;
        updatingPlaybackPosition = true;
        PlaybackPositionSeconds = 0;
        updatingPlaybackPosition = false;
        RefreshDerivedState();
    }

    private AudioCaptureOptions CurrentCaptureOptions()
    {
        return new AudioCaptureOptions
        {
            MicrophoneDeviceId = SelectedMicrophoneDevice?.Id,
            SystemDeviceId = SelectedSystemDevice?.Id
        };
    }

    private void SaveSettings()
    {
        settings.RecordingsFolderPath = library.FolderPath;
        settingsStore.Save(settings);
    }

    private void RefreshDerivedState()
    {
        OnPropertyChanged(nameof(RecordingButtonText));
        OnPropertyChanged(nameof(PauseButtonText));
        OnPropertyChanged(nameof(RecordingButtonBrush));
        OnPropertyChanged(nameof(StatusPillText));
        OnPropertyChanged(nameof(StatusPillBackgroundBrush));
        OnPropertyChanged(nameof(StatusPillBorderBrush));
        OnPropertyChanged(nameof(StatusPillForegroundBrush));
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
        OnPropertyChanged(nameof(SelectedTheme));
        OnPropertyChanged(nameof(PrivacyBoundaryText));
        OnPropertyChanged(nameof(DeviceStatusText));
        OnPropertyChanged(nameof(PlaybackPositionText));
        OnPropertyChanged(nameof(TrimRangeText));
        OnPropertyChanged(nameof(MeterOpacity));
        OnPropertyChanged(nameof(HasActiveTrim));
        OnPropertyChanged(nameof(TranscribeHelpText));
        OnPropertyChanged(nameof(ExportDestinationText));
        OnPropertyChanged(nameof(ExportPreviewText));
        OnPropertyChanged(nameof(HasExportPreview));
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
        OnPropertyChanged(nameof(HasQueueJobs));
        OnPropertyChanged(nameof(HasFailedJobs));
        OnPropertyChanged(nameof(ShowQueueBanner));
        OnPropertyChanged(nameof(CanSelectRecordings));
        OnPropertyChanged(nameof(CanUseSelectedRecordingActions));
        OnPropertyChanged(nameof(CanPauseRecording));
        OnPropertyChanged(nameof(CanRename));
        OnPropertyChanged(nameof(CanPlaySelected));
        OnPropertyChanged(nameof(CanTranscribe));
        OnPropertyChanged(nameof(CanSummarize));
        OnPropertyChanged(nameof(CanCopyTranscript));
        OnPropertyChanged(nameof(CanCopySummary));
        OnPropertyChanged(nameof(CanExportTranscript));
        OnPropertyChanged(nameof(CanSaveTranscript));
        OnPropertyChanged(nameof(MicrophoneStatus));
        OnPropertyChanged(nameof(SystemStatus));
    }

    public void Dispose()
    {
        libraryWatcher?.Dispose();
        libraryWatcher = null;
        libraryRefreshTimer.Stop();
        elapsedTimer.Stop();
        playbackTimer.Stop();
        recorder.SourceLevelUpdated -= OnSourceLevelUpdated;
        mediaPlayer.Close();
        queueGate.Dispose();
        if (recorder is IDisposable disposableRecorder)
        {
            disposableRecorder.Dispose();
        }
    }

    private static string ReadTextIfExists(string path)
    {
        return File.Exists(path) ? File.ReadAllText(path) : "";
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
            StatusMessage = $"Could not copy: {ex.Message}";
        }
    }

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private void ShowError(string message)
    {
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
            return "full recording";
        }

        return $"{FormatDuration(TimeSpan.FromSeconds(start))}-{FormatDuration(TimeSpan.FromSeconds(end))}";
    }

    private static string DefaultMeetingName(DateTimeOffset date)
    {
        return $"Meeting {date.LocalDateTime:yyyy-MM-dd HH.mm}";
    }

    private static string FormatDuration(TimeSpan duration)
    {
        return duration.TotalHours >= 1
            ? duration.ToString(@"hh\:mm\:ss")
            : duration.ToString(@"mm\:ss");
    }
}
