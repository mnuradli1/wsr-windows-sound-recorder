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

public partial class MainViewModel : ObservableObject
{
    private readonly IAudioRecorder recorder;
    private readonly IAIService aiService;
    private readonly IAudioDeviceCatalog deviceCatalog;
    private readonly AppSettingsStore settingsStore;
    private readonly WindowsCredentialStore credentialStore;
    private readonly DispatcherTimer elapsedTimer;
    private readonly DispatcherTimer playbackTimer;
    private readonly Stopwatch activeSegmentStopwatch = new();
    private readonly MediaPlayer mediaPlayer = new();
    private readonly List<string> completedSegmentPaths = [];
    private readonly SemaphoreSlim queueGate = new(1, 1);
    private readonly List<string> temporaryTranscriptionFiles = [];
    private AppSettings settings;
    private RecordingLibrary library;
    private RecordingSessionManifestStore sessionStore;
    private TranscriptionJobStore jobStore;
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
        PlaybackSpeeds = [0.75, 1, 1.25, 1.5, 2];

        SelectedSource = settings.SelectedSource;
        SelectedProvider = settings.Provider;
        SelectedSort = settings.RecordingSort;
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
        mediaPlayer.MediaEnded += (_, _) =>
        {
            IsPlaying = false;
            playbackTimer.Stop();
            RefreshDerivedState();
        };

        LoadRecordings();
        LoadJobs();
        SaveSettings();
    }

    public IReadOnlyList<AudioSource> Sources { get; }
    public IReadOnlyList<AIProvider> Providers { get; }
    public IReadOnlyList<RecordingSortOption> SortOptions { get; }
    public IReadOnlyList<TranscriptExportFormat> ExportFormats { get; }
    public IReadOnlyList<double> PlaybackSpeeds { get; }
    public AppSettings Settings => settings;
    public string FolderPath => library.FolderPath;
    public string RecordingButtonText => IsRecording ? "Stop" : "Record";
    public string PauseButtonText => IsRecordingPaused ? "Resume" : "Pause";
    public System.Windows.Media.Brush RecordingButtonBrush => IsRecording
        ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(220, 38, 38))
        : new SolidColorBrush(System.Windows.Media.Color.FromRgb(37, 99, 235));
    public string StatusPillText => IsRecordingPaused ? "Paused" : IsRecording ? "Recording" : IsQueueRunning ? "AI Queue" : IsBusy ? "Working" : SelectedRecording is null ? "Ready" : "Saved";
    public string SelectedRecordingTitle => SelectedRecording?.DisplayName ?? "No recording selected";
    public string SelectedRecordingPath => SelectedRecording?.AudioPath ?? "Record something or choose an item from history.";
    public string SelectedRecordingMeta => SelectedRecording is null
        ? "The next recording will be saved locally."
        : $"{SelectedRecording.Source.ToDisplayName()} | {FormatDuration(TimeSpan.FromSeconds(SelectedRecording.DurationSeconds))} | {SelectedRecording.StartedAt.LocalDateTime:MMM d, yyyy h:mm tt}";
    public string SourceHintText => IsRecording
        ? IsRecordingPaused ? $"Paused: {SelectedSource.ToDisplayName()}" : $"Recording source: {SelectedSource.ToDisplayName()}"
        : $"Next recording: {SelectedSource.ToDisplayName()}";
    public string RecordingCountText => Recordings.Count == 1 ? "1 recording" : $"{Recordings.Count} recordings";
    public string PlayButtonText => IsPlaying ? "Pause" : "Play";
    public string TranscribeButtonText => IsQueueRunning ? "Queued" : "Transcribe";
    public string ApiKeyStatus => HasApiKeyForSelectedProvider ? $"{SelectedProvider.ToDisplayName()} key ready" : $"{SelectedProvider.ToDisplayName()} key missing";
    public string FolderReadinessText => Directory.Exists(library.FolderPath) ? "Folder ready" : "Folder will be created";
    public string AiReadinessText => HasApiKeyForSelectedProvider ? "AI ready" : "AI key missing";
    public string PrivacyBoundaryText => "Local until Transcribe";
    public string SelectedRecordingStatusText => SelectedRecording is null ? "No recording selected" : "Audio saved locally";
    public string DeviceStatusText => SystemDevices.Count <= 1 && SelectedSource != AudioSource.Microphone
        ? "No active system output was found; Windows default may fail."
        : "Devices ready";
    public string PlaybackPositionText => $"{FormatDuration(TimeSpan.FromSeconds(PlaybackPositionSeconds))} / {FormatDuration(TimeSpan.FromSeconds(SelectedRecordingDurationSeconds))}";
    public string TrimRangeText => TrimEndSeconds > 0 && SelectedRecordingDurationSeconds > 0
        ? $"AI trim: {FormatDuration(TimeSpan.FromSeconds(TrimStartSeconds))} to {FormatDuration(TimeSpan.FromSeconds(TrimEndSeconds))}"
        : "AI trim: full recording";
    public double SelectedRecordingDurationSeconds => SelectedRecording?.DurationSeconds ?? 0;
    public bool HasApiKeyForSelectedProvider => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ApiKeyEnvironmentVariable(SelectedProvider)));
    public bool HasSelectedRecording => SelectedRecording is not null;
    public bool CanSelectRecordings => !IsRecording && !IsBusy;
    public bool CanUseSelectedRecordingActions => HasSelectedRecording && !IsRecording && !IsBusy;
    public bool CanPauseRecording => IsRecording;
    public bool CanRename => CanUseSelectedRecordingActions && !string.IsNullOrWhiteSpace(RenameDraft);
    public bool CanPlaySelected => CanUseSelectedRecordingActions && SelectedRecording is not null && File.Exists(SelectedRecording.AudioPath);
    public bool CanTranscribe => CanUseSelectedRecordingActions && HasApiKeyForSelectedProvider;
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
        StopPlayback();
        LoadWaveform();
        ResetTrimToSelection();
        RefreshDerivedState();
    }

    partial void OnSearchTextChanged(string value)
    {
        ApplyLibraryFilter();
    }

    partial void OnSelectedSortChanged(RecordingSortOption value)
    {
        settings.RecordingSort = value;
        SaveSettings();
        ApplyLibraryFilter();
    }

    partial void OnIsBusyChanged(bool value) => RefreshDerivedState();
    partial void OnIsRecordingChanged(bool value) => RefreshDerivedState();
    partial void OnIsRecordingPausedChanged(bool value) => RefreshDerivedState();
    partial void OnIsQueueRunningChanged(bool value) => RefreshDerivedState();
    partial void OnTranscriptTextChanged(string value) => RefreshDerivedState();
    partial void OnSummaryTextChanged(string value) => RefreshDerivedState();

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
    }

    partial void OnTrimEndSecondsChanged(double value)
    {
        OnPropertyChanged(nameof(TrimRangeText));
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

        QueueTranscription(recording, replacingExistingTranscript: File.Exists(recording.TranscriptPath), job.AttemptCount);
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
            StatusMessage = ex.Message;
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
            StatusMessage = $"Exported {Path.GetFileName(path)}";
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{path}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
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
            StatusMessage = ex.Message;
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
            StatusMessage = ex.Message;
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
            StatusMessage = ex.Message;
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
            StatusMessage = ex.Message;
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
            StatusMessage = ex.Message;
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

    private void QueueTranscription(RecordingItem recording, bool replacingExistingTranscript, int previousAttemptCount = 0)
    {
        var job = TranscriptionJob.Queue(recording, SelectedProvider, replacingExistingTranscript, previousAttemptCount);
        jobStore.Save(job);
        LoadJobs();
        StatusMessage = $"Queued {recording.DisplayName}";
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
            audioPathForTranscription = PrepareTranscriptionAudioPath(recording);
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
            StatusMessage = ex.Message;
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

    private string PrepareTranscriptionAudioPath(RecordingItem recording)
    {
        if (TrimStartSeconds <= 0 && (TrimEndSeconds <= 0 || TrimEndSeconds >= recording.DurationSeconds - 0.1))
        {
            return recording.AudioPath;
        }

        var output = Path.Combine(Path.GetTempPath(), $"wsr-trim-{recording.Id:N}-{Guid.NewGuid():N}.wav");
        WaveAudioTools.TrimToWave(recording.AudioPath, output, TrimStartSeconds, TrimEndSeconds);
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
        OnPropertyChanged(nameof(SelectedRecordingTitle));
        OnPropertyChanged(nameof(SelectedRecordingPath));
        OnPropertyChanged(nameof(SelectedRecordingMeta));
        OnPropertyChanged(nameof(SelectedRecordingStatusText));
        OnPropertyChanged(nameof(SourceHintText));
        OnPropertyChanged(nameof(TranscribeButtonText));
        OnPropertyChanged(nameof(ApiKeyStatus));
        OnPropertyChanged(nameof(FolderPath));
        OnPropertyChanged(nameof(FolderReadinessText));
        OnPropertyChanged(nameof(AiReadinessText));
        OnPropertyChanged(nameof(PrivacyBoundaryText));
        OnPropertyChanged(nameof(DeviceStatusText));
        OnPropertyChanged(nameof(PlaybackPositionText));
        OnPropertyChanged(nameof(TrimRangeText));
        OnPropertyChanged(nameof(SelectedRecordingDurationSeconds));
        OnPropertyChanged(nameof(HasApiKeyForSelectedProvider));
        OnPropertyChanged(nameof(HasSelectedRecording));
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

    private static string ApiKeyEnvironmentVariable(AIProvider provider) => provider switch
    {
        AIProvider.ElevenLabs => "ELEVENLABS_API_KEY",
        AIProvider.OpenAI => "OPENAI_API_KEY",
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null)
    };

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
