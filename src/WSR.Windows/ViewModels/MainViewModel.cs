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

namespace WSR.Windows.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly IAudioRecorder recorder;
    private readonly IAIService aiService;
    private readonly RecordingLibrary library;
    private readonly DispatcherTimer elapsedTimer;
    private readonly Stopwatch stopwatch = new();
    private readonly MediaPlayer mediaPlayer = new();
    private string? temporaryAudioPath;
    private DateTimeOffset recordingStartedAt;
    private AudioSource activeRecordingSource;

    [ObservableProperty]
    private ObservableCollection<RecordingItem> recordings = [];

    [ObservableProperty]
    private RecordingItem? selectedRecording;

    [ObservableProperty]
    private AudioSource selectedSource = AudioSource.Microphone;

    [ObservableProperty]
    private string statusMessage = "Ready";

    [ObservableProperty]
    private bool isRecording;

    [ObservableProperty]
    private bool isBusy;

    [ObservableProperty]
    private bool isPlaying;

    [ObservableProperty]
    private float microphoneLevel;

    [ObservableProperty]
    private float systemLevel;

    [ObservableProperty]
    private string elapsedText = "00:00";

    [ObservableProperty]
    private string transcriptText = "";

    [ObservableProperty]
    private string summaryText = "";

    [ObservableProperty]
    private string renameDraft = "";

    [ObservableProperty]
    private string elevenLabsKeyDraft = "";

    public MainViewModel(IAudioRecorder recorder, IAIService aiService)
    {
        this.recorder = recorder;
        this.aiService = aiService;
        var music = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var folder = Path.Combine(string.IsNullOrWhiteSpace(music) ? home : music, "WSR Recordings");
        library = new RecordingLibrary(folder);
        Sources = Enum.GetValues<AudioSource>();

        recorder.SourceLevelUpdated += OnSourceLevelUpdated;
        elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        elapsedTimer.Tick += (_, _) => ElapsedText = FormatDuration(stopwatch.Elapsed);
        mediaPlayer.MediaEnded += (_, _) =>
        {
            IsPlaying = false;
            OnPropertyChanged(nameof(PlayButtonText));
        };

        LoadRecordings();
    }

    public IReadOnlyList<AudioSource> Sources { get; }
    public string FolderPath => library.FolderPath;
    public string RecordingButtonText => IsRecording ? "Stop Recording" : "Record";
    public Brush RecordingButtonBrush => IsRecording ? new SolidColorBrush(Color.FromRgb(220, 38, 38)) : new SolidColorBrush(Color.FromRgb(37, 99, 235));
    public string StatusPillText => IsRecording ? "Recording" : IsBusy ? "Working" : SelectedRecording is null ? "Ready" : "Saved";
    public string SelectedRecordingTitle => SelectedRecording?.DisplayName ?? "No recording selected";
    public string SelectedRecordingPath => SelectedRecording?.AudioPath ?? "Record something or choose an item from history.";
    public string SelectedRecordingMeta => SelectedRecording is null
        ? "The next recording will be saved locally."
        : $"{SelectedRecording.Source.ToDisplayName()} | {FormatDuration(TimeSpan.FromSeconds(SelectedRecording.DurationSeconds))} | {SelectedRecording.StartedAt.LocalDateTime:MMM d, yyyy h:mm tt}";
    public string SourceHintText => IsRecording
        ? $"Recording source: {activeRecordingSource.ToDisplayName()}"
        : $"Next recording: {SelectedSource.ToDisplayName()}";
    public string RecordingCountText => Recordings.Count == 1 ? "1 recording" : $"{Recordings.Count} recordings";
    public string PlayButtonText => IsPlaying ? "Pause" : "Play";
    public string TranscribeButtonText => IsBusy ? "Working..." : "Transcribe";
    public string ElevenLabsStatus => HasElevenLabsKey ? "Key loaded for this session" : "Key not loaded";
    public string FolderReadinessText => Directory.Exists(library.FolderPath) ? "Folder ready" : "Folder will be created";
    public string AiReadinessText => HasElevenLabsKey ? "AI ready" : "AI key missing";
    public string PrivacyBoundaryText => "Local until Transcribe";
    public string SelectedRecordingStatusText => SelectedRecording is null ? "No recording selected" : "Audio saved locally";
    public bool HasElevenLabsKey => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ELEVENLABS_API_KEY"));
    public bool HasSelectedRecording => SelectedRecording is not null;
    public bool CanSelectRecordings => !IsRecording && !IsBusy;
    public bool CanUseSelectedRecordingActions => HasSelectedRecording && !IsRecording && !IsBusy;
    public bool CanRename => CanUseSelectedRecordingActions && !string.IsNullOrWhiteSpace(RenameDraft);
    public bool CanPlaySelected => CanUseSelectedRecordingActions && SelectedRecording is not null && File.Exists(SelectedRecording.AudioPath);
    public bool CanOpenSelectedInExplorer => CanUseSelectedRecordingActions && SelectedRecording is not null && GetExistingRecordingFolder(SelectedRecording) is not null;
    public bool CanTranscribe => CanUseSelectedRecordingActions && HasElevenLabsKey;
    public bool CanSummarize => CanUseSelectedRecordingActions && !string.IsNullOrWhiteSpace(TranscriptText);
    public bool CanCopyTranscript => !string.IsNullOrWhiteSpace(TranscriptText);
    public bool CanCopySummary => !string.IsNullOrWhiteSpace(SummaryText);
    public string MicrophoneStatus => IsRecording && MicrophoneLevel < 0.02f ? "no signal" : IsRecording ? "signal detected" : "idle";
    public string SystemStatus => IsRecording && SystemLevel < 0.02f ? "no signal" : IsRecording ? "capturing audio" : "idle";

    partial void OnSelectedRecordingChanged(RecordingItem? value)
    {
        LoadSelectedSidecars();
        RenameDraft = value?.DisplayName ?? "";
        StopPlayback();
        RefreshDerivedState();
    }

    partial void OnIsBusyChanged(bool value)
    {
        RefreshDerivedState();
    }

    partial void OnIsRecordingChanged(bool value)
    {
        RefreshDerivedState();
    }

    partial void OnSelectedSourceChanged(AudioSource value)
    {
        RefreshDerivedState();
    }

    partial void OnTranscriptTextChanged(string value)
    {
        RefreshDerivedState();
    }

    partial void OnSummaryTextChanged(string value)
    {
        RefreshDerivedState();
    }

    partial void OnRenameDraftChanged(string value)
    {
        OnPropertyChanged(nameof(CanRename));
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
            await StopRecordingAsync();
        }
        else
        {
            await StartRecordingAsync();
        }
    }

    [RelayCommand]
    private void Refresh()
    {
        LoadRecordings();
        StatusMessage = "History refreshed";
    }

    [RelayCommand]
    private void ApplySessionKey()
    {
        var normalized = ElevenLabsKeyDraft.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            StatusMessage = "Paste an ElevenLabs key first.";
            return;
        }

        Environment.SetEnvironmentVariable("ELEVENLABS_API_KEY", normalized);
        ElevenLabsKeyDraft = "";
        OnPropertyChanged(nameof(ElevenLabsStatus));
        OnPropertyChanged(nameof(HasElevenLabsKey));
        OnPropertyChanged(nameof(AiReadinessText));
        RefreshDerivedState();
        StatusMessage = "ElevenLabs session key loaded";
    }

    [RelayCommand]
    private async Task TranscribeSelectedAsync()
    {
        var recording = SelectedRecording;
        if (recording is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        StatusMessage = $"Transcribing {recording.DisplayName}";
        try
        {
            var response = await aiService.TranscribeAsync(recording.AudioPath, AIProvider.ElevenLabs);
            library.WriteTranscript(response.Text, recording);
            library.WriteTranscriptSegments(response.Segments, recording);
            if (SelectedRecording?.Id == recording.Id)
            {
                TranscriptText = response.Text;
                SummaryText = ReadTextIfExists(recording.SummaryPath);
            }
            StatusMessage = "Transcript ready";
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
        if (SelectedRecording is null)
        {
            return;
        }

        try
        {
            var result = MessageBox.Show(
                $"Delete \"{SelectedRecording.DisplayName}\" and its transcript/summary files from this PC?\n\nThis cannot be undone.",
                "Delete recording?",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (result != MessageBoxResult.Yes)
            {
                StatusMessage = "Delete cancelled";
                return;
            }

            StopPlayback();
            library.Delete(SelectedRecording);
            SelectedRecording = null;
            TranscriptText = "";
            SummaryText = "";
            LoadRecordings();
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
    private void OpenSelectedInExplorer()
    {
        var recording = SelectedRecording;
        if (recording is null)
        {
            StatusMessage = "No recording selected.";
            return;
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
            OnPropertyChanged(nameof(PlayButtonText));
            StatusMessage = "Playback paused";
            return;
        }

        mediaPlayer.Open(new Uri(SelectedRecording.AudioPath));
        mediaPlayer.Play();
        IsPlaying = true;
        OnPropertyChanged(nameof(PlayButtonText));
        StatusMessage = $"Playing {SelectedRecording.DisplayName}";
    }

    private async Task StartRecordingAsync()
    {
        try
        {
            recordingStartedAt = DateTimeOffset.UtcNow;
            activeRecordingSource = SelectedSource;
            temporaryAudioPath = Path.Combine(library.FolderPath, $".in-progress-{activeRecordingSource.ToWireValue()}-{Guid.NewGuid()}.wav");
            Directory.CreateDirectory(library.FolderPath);
            await recorder.StartAsync(activeRecordingSource, temporaryAudioPath);
            stopwatch.Restart();
            elapsedTimer.Start();
            IsRecording = true;
            OnPropertyChanged(nameof(RecordingButtonText));
            StatusMessage = $"Recording {activeRecordingSource.ToDisplayName()}";
        }
        catch (Exception ex)
        {
            ResetRecordingState();
            StatusMessage = ex.Message;
        }
    }

    private async Task StopRecordingAsync()
    {
        try
        {
            await recorder.StopAsync();
            stopwatch.Stop();
            elapsedTimer.Stop();

            var capturedPath = temporaryAudioPath;
            if (capturedPath is null || !File.Exists(capturedPath))
            {
                throw new InvalidOperationException("No captured audio file was available to save.");
            }

            var recording = library.FinishRecording(
                capturedPath,
                DefaultMeetingName(recordingStartedAt),
                activeRecordingSource,
                recordingStartedAt,
                DateTimeOffset.UtcNow,
                stopwatch.Elapsed.TotalSeconds,
                1);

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
        Recordings = new ObservableCollection<RecordingItem>(library.LoadRecordings());
        if (SelectedRecording is null || Recordings.All(item => item.Id != SelectedRecording.Id))
        {
            SelectedRecording = Recordings.FirstOrDefault();
        }
        OnPropertyChanged(nameof(RecordingCountText));
        OnPropertyChanged(nameof(FolderReadinessText));
        RefreshDerivedState();
    }

    private void OnSourceLevelUpdated(AudioSignalChannel channel, float level)
    {
        Application.Current.Dispatcher.Invoke(() =>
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
        });
    }

    private void ResetRecordingState()
    {
        IsRecording = false;
        temporaryAudioPath = null;
        MicrophoneLevel = 0;
        SystemLevel = 0;
        stopwatch.Reset();
        elapsedTimer.Stop();
        ElapsedText = "00:00";
        OnPropertyChanged(nameof(RecordingButtonText));
        OnPropertyChanged(nameof(MicrophoneStatus));
        OnPropertyChanged(nameof(SystemStatus));
        RefreshDerivedState();
    }

    private void LoadSelectedSidecars()
    {
        if (SelectedRecording is null)
        {
            TranscriptText = "";
            SummaryText = "";
            return;
        }

        TranscriptText = ReadTextIfExists(SelectedRecording.TranscriptPath);
        SummaryText = ReadTextIfExists(SelectedRecording.SummaryPath);
    }

    private void StopPlayback()
    {
        mediaPlayer.Stop();
        mediaPlayer.Close();
        IsPlaying = false;
        OnPropertyChanged(nameof(PlayButtonText));
    }

    private void RefreshDerivedState()
    {
        OnPropertyChanged(nameof(RecordingButtonText));
        OnPropertyChanged(nameof(RecordingButtonBrush));
        OnPropertyChanged(nameof(StatusPillText));
        OnPropertyChanged(nameof(SelectedRecordingTitle));
        OnPropertyChanged(nameof(SelectedRecordingPath));
        OnPropertyChanged(nameof(SelectedRecordingMeta));
        OnPropertyChanged(nameof(SelectedRecordingStatusText));
        OnPropertyChanged(nameof(SourceHintText));
        OnPropertyChanged(nameof(TranscribeButtonText));
        OnPropertyChanged(nameof(ElevenLabsStatus));
        OnPropertyChanged(nameof(AiReadinessText));
        OnPropertyChanged(nameof(PrivacyBoundaryText));
        OnPropertyChanged(nameof(HasSelectedRecording));
        OnPropertyChanged(nameof(CanSelectRecordings));
        OnPropertyChanged(nameof(CanUseSelectedRecordingActions));
        OnPropertyChanged(nameof(CanRename));
        OnPropertyChanged(nameof(CanPlaySelected));
        OnPropertyChanged(nameof(CanOpenSelectedInExplorer));
        OnPropertyChanged(nameof(CanTranscribe));
        OnPropertyChanged(nameof(CanSummarize));
        OnPropertyChanged(nameof(CanCopyTranscript));
        OnPropertyChanged(nameof(CanCopySummary));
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
            Clipboard.SetText(value);
            StatusMessage = successMessage;
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not copy: {ex.Message}";
        }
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
