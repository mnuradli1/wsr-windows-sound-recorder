using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WSR.Core.Models;
using WSR.Services.Audio;
using WSR.Windows.Services;

namespace WSR.Windows.ViewModels;

public enum PlaybackNotificationKind
{
    Status,
    Error
}

public sealed class PlaybackNotificationEventArgs : EventArgs
{
    public PlaybackNotificationEventArgs(
        PlaybackNotificationKind kind,
        string message,
        string? outputPath = null)
    {
        Kind = kind;
        Message = message;
        OutputPath = outputPath;
    }

    public PlaybackNotificationKind Kind { get; }
    public string Message { get; }
    public string? OutputPath { get; }
}

public sealed class PlaybackSpeedChangedEventArgs : EventArgs
{
    public PlaybackSpeedChangedEventArgs(double speed)
    {
        Speed = speed;
    }

    public double Speed { get; }
}

/// <summary>
/// Owns the complete presentation lifecycle for listening to and trimming a
/// selected recording. Shell concerns such as banners and settings persistence
/// are surfaced as events instead of being performed here.
/// </summary>
public partial class PlaybackViewModel : ObservableObject, IDisposable
{
    private const int WaveformCacheCapacity = 64;

    private readonly IAudioPlaybackEngine playbackEngine;
    private readonly DispatcherTimer playbackTimer;
    private readonly Func<string, CancellationToken, IReadOnlyList<double>> waveformReader;
    private readonly Action<string, string, double, double> trimWriter;
    private readonly Action<Action> dispatch;
    private readonly object waveformGate = new();
    private readonly Dictionary<WaveformFileStamp, IReadOnlyList<double>> waveformCache = [];
    private readonly Queue<WaveformFileStamp> waveformCacheOrder = [];
    private CancellationTokenSource? waveformCancellation;
    private Task waveformTask = Task.CompletedTask;
    private long waveformVersion;
    private string? openedAudioPath;
    private bool updatingPlaybackPosition;
    private bool normalizingPlaybackSpeed;
    private bool normalizingTrimRange;
    private bool isSavingTrim;
    private double? activeTrimPreviewEndSeconds;
    private bool disposed;

    [ObservableProperty]
    private RecordingItem? selectedRecording;

    [ObservableProperty]
    private ObservableCollection<double> waveformPeaks = [];

    [ObservableProperty]
    private bool isWaveformLoading;

    [ObservableProperty]
    private bool isPlaying;

    [ObservableProperty]
    private bool actionsEnabled = true;

    [ObservableProperty]
    private double playbackSpeed = 1;

    [ObservableProperty]
    private double playbackPositionSeconds;

    [ObservableProperty]
    private double trimStartSeconds;

    [ObservableProperty]
    private double trimEndSeconds;

    [ObservableProperty]
    private DualChannelMonitorMode selectedMonitorMode = DualChannelMonitorMode.CenteredMono;

    [ObservableProperty]
    private bool enableSmartSpeedSkipSilence;

    [ObservableProperty]
    private bool enableLoudnessNormalization = true;

    [ObservableProperty]
    private bool enableVoiceClarity;

    public PlaybackViewModel(
        double initialPlaybackSpeed = 1,
        Func<string, IReadOnlyList<double>>? waveformReader = null,
        Action<string, string, double, double>? trimWriter = null,
        Action<Action>? dispatch = null,
        Func<string, CancellationToken, IReadOnlyList<double>>? cancellableWaveformReader = null,
        IAudioPlaybackEngine? playbackEngine = null)
    {
        this.playbackEngine = playbackEngine ?? new MediaPlayerPlaybackEngine();
        this.waveformReader = cancellableWaveformReader
            ?? (waveformReader is null
                ? static (path, cancellationToken) =>
                    WaveformAnalyzer.ReadPeaks(path, cancellationToken: cancellationToken)
                : (path, cancellationToken) =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return waveformReader(path);
                });
        this.trimWriter = trimWriter ?? WaveAudioTools.TrimToWave;
        this.dispatch = dispatch ?? CreateDispatcherDispatch();

        playbackSpeed = IsValidPlaybackSpeed(initialPlaybackSpeed)
            ? initialPlaybackSpeed
            : 1;
        this.playbackEngine.SpeedRatio = playbackSpeed;
        this.playbackEngine.MediaOpened += OnMediaOpened;
        this.playbackEngine.MediaEnded += OnMediaEnded;
        this.playbackEngine.MediaFailed += OnMediaFailed;

        playbackTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        playbackTimer.Tick += OnPlaybackTimerTick;
    }

    public event EventHandler<PlaybackNotificationEventArgs>? NotificationRaised;
    public event EventHandler<PlaybackSpeedChangedEventArgs>? PlaybackSpeedPreferenceChanged;

    public IReadOnlyList<double> PlaybackSpeeds { get; } = [0.75, 1, 1.25, 1.5, 2];
    public IReadOnlyList<DualChannelMonitorMode> MonitorModes { get; } = Enum.GetValues<DualChannelMonitorMode>();
    public bool IsDualChannelSelectedRecording =>
        SelectedRecording?.Metadata.ChannelLayout == RecordingChannelLayout.DualMeRemote;

    partial void OnSelectedMonitorModeChanged(DualChannelMonitorMode value)
    {
        if (playbackEngine is WasapiAudioPlaybackEngine wasapi)
        {
            wasapi.MonitorMode = value;
        }
    }

    partial void OnEnableSmartSpeedSkipSilenceChanged(bool value)
    {
        if (playbackEngine is WasapiAudioPlaybackEngine wasapi)
        {
            wasapi.EnableSmartSpeedSkipSilence = value;
        }
    }

    partial void OnEnableLoudnessNormalizationChanged(bool value)
    {
        if (playbackEngine is WasapiAudioPlaybackEngine wasapi)
        {
            wasapi.EnableLoudnessNormalization = value;
        }
    }

    partial void OnEnableVoiceClarityChanged(bool value)
    {
        if (playbackEngine is WasapiAudioPlaybackEngine wasapi)
        {
            wasapi.EnableVoiceClarity = value;
        }
    }

    public string PlayButtonText => L(IsPlaying ? "ActionPause" : "ActionPlay");
    public double SelectedRecordingDurationSeconds
    {
        get
        {
            var duration = SelectedRecording?.DurationSeconds ?? 0;
            return double.IsFinite(duration) && duration > 0
                ? Math.Min(duration, TimeSpan.MaxValue.TotalSeconds)
                : 0;
        }
    }
    public bool HasSelectedRecording => SelectedRecording is not null;
    public bool CanPlaySelected => ActionsEnabled
        && SelectedRecording is not null
        && File.Exists(SelectedRecording.AudioPath);
    public bool CanSeek => SelectedRecording is not null && SelectedRecordingDurationSeconds > 0;
    public bool CanSaveTrimmedCopy => ActionsEnabled
        && !isSavingTrim
        && CanPlaySelected
        && !CurrentTrimRange.IsEmpty;
    public AudioTrimRange CurrentTrimRange => AudioTrimRange.Normalize(
        TrimStartSeconds,
        TrimEndSeconds,
        SelectedRecordingDurationSeconds);
    public bool HasActiveTrim => SelectedRecording is not null
        && CurrentTrimRange.IsActive(SelectedRecordingDurationSeconds);
    public bool CanPreviewTrimRange => CanPlaySelected
        && HasActiveTrim
        && !CurrentTrimRange.IsEmpty;
    public string PlaybackPositionText => $"{FormatDuration(PlaybackPositionSeconds)} / {FormatDuration(SelectedRecordingDurationSeconds)}";
    public string TrimRangeValueText => TrimEndSeconds > 0 && SelectedRecordingDurationSeconds > 0
        ? F("TrimRangeBetween", FormatDuration(CurrentTrimRange.StartSeconds), FormatDuration(CurrentTrimRange.EndSeconds))
        : L("FullRecording");
    public string TrimRangeText => F("AiTrimFormat", TrimRangeValueText);
    public string SelectedRecordingTitle => SelectedRecording?.DisplayName ?? L("NoRecordingSelected");
    public string SelectedRecordingPath => SelectedRecording?.AudioPath ?? L("SelectRecordingPathHint");
    public string SelectedRecordingMeta => SelectedRecording is null
        ? L("NextRecordingSavedLocally")
        : SelectedRecording.IsNoteOnly
            ? (SelectedRecording.HasFolder
                ? $"{L("StandaloneNoteMetaLabel")} · {SelectedRecording.FolderName} · {SelectedRecording.StartedAt.LocalDateTime.ToString("g", LocalizationService.Current.Culture)}"
                : $"{L("StandaloneNoteMetaLabel")} · {SelectedRecording.StartedAt.LocalDateTime.ToString("g", LocalizationService.Current.Culture)}")
            : F(
                "SelectedRecordingMetaFormat",
                LocalizedDisplayNames.AudioSource(SelectedRecording.Source),
                FormatDuration(SelectedRecording.DurationSeconds),
                SelectedRecording.StartedAt.LocalDateTime.ToString("g", LocalizationService.Current.Culture));

    /// <summary>
    /// Forces all selection-derived state to reload, including when the caller
    /// has updated the currently selected metadata instance in place.
    /// </summary>
    public void LoadRecording(RecordingItem? recording)
    {
        ThrowIfDisposed();
        if (recording?.Metadata.ChannelLayout == RecordingChannelLayout.DualMeRemote)
        {
            if (playbackEngine is WasapiAudioPlaybackEngine wasapi)
            {
                wasapi.MonitorMode = SelectedMonitorMode;
            }
        }
        else if (playbackEngine is WasapiAudioPlaybackEngine standardWasapi)
        {
            standardWasapi.MonitorMode = DualChannelMonitorMode.OriginalStereo;
        }

        OnPropertyChanged(nameof(IsDualChannelSelectedRecording));
        if (ReferenceEquals(SelectedRecording, recording))
        {
            LoadSelectedRecordingState();
            return;
        }

        SelectedRecording = recording;
    }

    /// <summary>
    /// Completes when the latest waveform analysis has finished. The UI does
    /// not need to await this; it is exposed for deterministic diagnostics and tests.
    /// </summary>
    public Task WhenWaveformLoadedAsync(CancellationToken cancellationToken = default)
    {
        Task task;
        lock (waveformGate)
        {
            task = waveformTask;
        }

        return cancellationToken.CanBeCanceled
            ? task.WaitAsync(cancellationToken)
            : task;
    }

    public void Seek(double seconds, bool announce = false)
    {
        ThrowIfDisposed();
        if (!CanSeek)
        {
            return;
        }

        PlaybackPositionSeconds = seconds;
        if (announce)
        {
            RaiseNotification(
                PlaybackNotificationKind.Status,
                F("JumpedToPosition", FormatDuration(PlaybackPositionSeconds)));
        }
    }

    public void PausePlayback(bool announce = false)
    {
        ThrowIfDisposed();
        activeTrimPreviewEndSeconds = null;
        if (!IsPlaying)
        {
            return;
        }

        playbackEngine.Pause();
        playbackTimer.Stop();
        IsPlaying = false;
        if (announce)
        {
            RaiseNotification(PlaybackNotificationKind.Status, L("PlaybackPaused"));
        }
    }

    public void StopPlayback(bool resetPosition = true)
    {
        if (disposed)
        {
            return;
        }

        playbackTimer.Stop();
        activeTrimPreviewEndSeconds = null;
        playbackEngine.Stop();
        playbackEngine.Close();
        openedAudioPath = null;
        IsPlaying = false;
        if (resetPosition)
        {
            SetPlaybackPositionFromPlayer(0);
        }
    }

    public string CreateDefaultTrimOutputPath()
    {
        ThrowIfDisposed();
        var recording = SelectedRecording
            ?? throw new InvalidOperationException(L("NoRecordingIsSelected"));
        return Path.Combine(recording.FolderPath, $"{recording.DisplayName}.trimmed.wav");
    }

    public string CreateDefaultHighlightClipPath(string extension = ".m4a")
    {
        ThrowIfDisposed();
        var recording = SelectedRecording
            ?? throw new InvalidOperationException(L("NoRecordingIsSelected"));
        var range = CurrentTrimRange;
        var ext = extension.StartsWith('.') ? extension : "." + extension;
        var startTag = TimeSpan.FromSeconds(range.StartSeconds).ToString(@"mm\-ss");
        var endTag = TimeSpan.FromSeconds(range.EndSeconds).ToString(@"mm\-ss");
        return Path.Combine(recording.FolderPath, $"{recording.DisplayName}.clip-{startTag}-to-{endTag}{ext}");
    }

    public bool TryExportHighlightClip(string outputPath, out string? savedPath)
    {
        ThrowIfDisposed();
        savedPath = null;
        var recording = SelectedRecording;
        if (!ActionsEnabled || recording is null || !File.Exists(recording.AudioPath))
        {
            RaiseNotification(PlaybackNotificationKind.Error, L("NoPlayableRecordingIsSelected"));
            return false;
        }

        var range = CurrentTrimRange;
        if (range.IsEmpty)
        {
            RaiseNotification(PlaybackNotificationKind.Error, L("TrimRangeEmpty"));
            return false;
        }

        try
        {
            var destination = Path.GetFullPath(string.IsNullOrWhiteSpace(outputPath)
                ? CreateDefaultHighlightClipPath()
                : outputPath);
            if (string.Equals(destination, Path.GetFullPath(recording.AudioPath), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(L("TrimCannotReplaceSource"));
            }

            WaveAudioTools.ExportClip(
                recording.AudioPath,
                destination,
                range.StartSeconds,
                range.EndSeconds,
                applyVoiceClarity: EnableVoiceClarity);
            savedPath = destination;
            RaiseNotification(
                PlaybackNotificationKind.Status,
                $"Exported highlight clip ({FormatDuration(range.StartSeconds)} – {FormatDuration(range.EndSeconds)}) to {Path.GetFileName(destination)}.",
                destination);
            return true;
        }
        catch (Exception ex)
        {
            RaiseNotification(PlaybackNotificationKind.Error, $"Highlight clip export failed: {ex.Message}");
            return false;
        }
    }

    public bool TrySaveTrimmedCopy(string? outputPath, out string? savedPath)
    {
        ThrowIfDisposed();
        savedPath = null;
        var recording = SelectedRecording;
        if (!ActionsEnabled || recording is null || !File.Exists(recording.AudioPath))
        {
            RaiseNotification(PlaybackNotificationKind.Error, L("NoPlayableRecordingIsSelected"));
            return false;
        }

        var range = CurrentTrimRange;
        if (range.IsEmpty)
        {
            RaiseNotification(PlaybackNotificationKind.Error, L("TrimRangeEmpty"));
            return false;
        }

        try
        {
            var destination = Path.GetFullPath(string.IsNullOrWhiteSpace(outputPath)
                ? CreateDefaultTrimOutputPath()
                : outputPath);
            if (string.Equals(
                    destination,
                    Path.GetFullPath(recording.AudioPath),
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(L("TrimCannotReplaceSource"));
            }

            trimWriter(
                recording.AudioPath,
                destination,
                range.StartSeconds,
                range.EndSeconds);
            savedPath = destination;
            RaiseNotification(
                PlaybackNotificationKind.Status,
                F("SavedFile", Path.GetFileName(destination)),
                destination);
            return true;
        }
        catch (Exception ex)
        {
            RaiseNotification(PlaybackNotificationKind.Error, ex.Message);
            return false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanTogglePlayback))]
    private void TogglePlayback()
    {
        ThrowIfDisposed();
        if (IsPlaying)
        {
            PausePlayback(announce: true);
            return;
        }

        activeTrimPreviewEndSeconds = null;
        StartPlayback();
    }

    [RelayCommand(CanExecute = nameof(CanPreviewActiveTrim))]
    private void PreviewTrimRange()
    {
        ThrowIfDisposed();
        var range = CurrentTrimRange;
        if (!CanPreviewTrimRange || range.IsEmpty)
        {
            return;
        }

        var currentPosition = PlaybackPositionSeconds;
        var previewStart = currentPosition >= range.StartSeconds
            && currentPosition < range.EndSeconds
                ? currentPosition
                : range.StartSeconds;

        activeTrimPreviewEndSeconds = range.EndSeconds;
        SetPlaybackPositionFromPlayer(previewStart);
        StartPlayback(L("TrimPreviewStarted"));
    }

    private void StartPlayback(string? startedStatus = null)
    {
        var recording = SelectedRecording;
        if (recording is null || !File.Exists(recording.AudioPath))
        {
            activeTrimPreviewEndSeconds = null;
            RaiseNotification(PlaybackNotificationKind.Error, L("NoPlayableRecordingSelected"));
            return;
        }

        try
        {
            var audioPath = Path.GetFullPath(recording.AudioPath);
            if (!string.Equals(openedAudioPath, audioPath, StringComparison.OrdinalIgnoreCase))
            {
                playbackEngine.Close();
                openedAudioPath = audioPath;
                playbackEngine.Open(audioPath);
            }

            if (activeTrimPreviewEndSeconds is null
                && SelectedRecordingDurationSeconds > 0
                && PlaybackPositionSeconds >= SelectedRecordingDurationSeconds - 0.05)
            {
                SetPlaybackPositionFromPlayer(0);
            }

            playbackEngine.Position = TimeSpan.FromSeconds(PlaybackPositionSeconds);
            playbackEngine.SpeedRatio = PlaybackSpeed;
            playbackEngine.Play();
            IsPlaying = true;
            playbackTimer.Start();
            RaiseNotification(
                PlaybackNotificationKind.Status,
                startedStatus ?? F("PlayingRecording", recording.DisplayName));
        }
        catch (Exception ex)
        {
            activeTrimPreviewEndSeconds = null;
            StopPlayback(resetPosition: false);
            RaiseNotification(PlaybackNotificationKind.Error, F("CouldNotPlayRecording", ex.Message));
        }
    }

    [RelayCommand(CanExecute = nameof(CanResetTrim))]
    private void ResetTrim()
    {
        ResetTrimToSelection();
        RaiseNotification(PlaybackNotificationKind.Status, L("TrimReset"));
    }

    [RelayCommand(CanExecute = nameof(CanSaveTrim))]
    private async Task SaveTrimmedCopyAsync()
    {
        await SaveTrimmedCopyToPathAsync(null);
    }

    public async Task<string?> SaveTrimmedCopyToPathAsync(
        string? outputPath,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var recording = SelectedRecording;
        if (!ActionsEnabled || isSavingTrim || recording is null || !File.Exists(recording.AudioPath))
        {
            RaiseNotification(PlaybackNotificationKind.Error, L("NoPlayableRecordingIsSelected"));
            return null;
        }

        var range = CurrentTrimRange;
        if (range.IsEmpty)
        {
            RaiseNotification(PlaybackNotificationKind.Error, L("TrimRangeEmpty"));
            return null;
        }

        string destination;
        try
        {
            destination = Path.GetFullPath(string.IsNullOrWhiteSpace(outputPath)
                ? CreateDefaultTrimOutputPath()
                : outputPath);
            if (string.Equals(
                    destination,
                    Path.GetFullPath(recording.AudioPath),
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(L("TrimCannotReplaceSource"));
            }
        }
        catch (Exception ex)
        {
            RaiseNotification(PlaybackNotificationKind.Error, ex.Message);
            return null;
        }

        isSavingTrim = true;
        RaiseAvailabilityChanged();
        try
        {
            var sourcePath = recording.AudioPath;
            await Task.Run(
                    () => trimWriter(sourcePath, destination, range.StartSeconds, range.EndSeconds),
                    cancellationToken)
                .ConfigureAwait(false);
            dispatch(() =>
            {
                if (!disposed)
                {
                    RaiseNotification(
                        PlaybackNotificationKind.Status,
                        F("SavedFile", Path.GetFileName(destination)),
                        destination);
                }
            });
            return destination;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            dispatch(() =>
            {
                if (!disposed)
                {
                    RaiseNotification(PlaybackNotificationKind.Error, ex.Message);
                }
            });
            return null;
        }
        finally
        {
            dispatch(() =>
            {
                isSavingTrim = false;
                if (!disposed)
                {
                    RaiseAvailabilityChanged();
                }
            });
        }
    }

    [RelayCommand(CanExecute = nameof(CanJumpToSegment))]
    private void JumpToSegment(TranscriptSegment? segment)
    {
        if (segment?.StartTime is null)
        {
            return;
        }

        Seek(segment.StartTime.Value, announce: true);
    }

    partial void OnSelectedRecordingChanged(RecordingItem? value)
    {
        LoadSelectedRecordingState();
    }

    partial void OnActionsEnabledChanged(bool value)
    {
        RaiseAvailabilityChanged();
    }

    partial void OnIsPlayingChanged(bool value)
    {
        OnPropertyChanged(nameof(PlayButtonText));
        TogglePlaybackCommand.NotifyCanExecuteChanged();
    }

    partial void OnPlaybackSpeedChanged(double value)
    {
        if (normalizingPlaybackSpeed)
        {
            return;
        }

        if (!IsValidPlaybackSpeed(value))
        {
            normalizingPlaybackSpeed = true;
            PlaybackSpeed = 1;
            normalizingPlaybackSpeed = false;
            value = 1;
        }

        playbackEngine.SpeedRatio = value;
        RaisePlaybackSpeedPreferenceChanged(value);
    }

    partial void OnPlaybackPositionSecondsChanged(double value)
    {
        var safeValue = double.IsFinite(value)
            ? Math.Clamp(value, 0, SelectedRecordingDurationSeconds)
            : 0;
        if (!updatingPlaybackPosition && !NearlyEqual(value, safeValue))
        {
            updatingPlaybackPosition = true;
            PlaybackPositionSeconds = safeValue;
            updatingPlaybackPosition = false;
        }

        if (!updatingPlaybackPosition && openedAudioPath is not null)
        {
            playbackEngine.Position = TimeSpan.FromSeconds(safeValue);
        }

        OnPropertyChanged(nameof(PlaybackPositionText));
    }

    partial void OnTrimStartSecondsChanged(double value)
    {
        NormalizeTrimRange();
    }

    partial void OnTrimEndSecondsChanged(double value)
    {
        NormalizeTrimRange();
    }

    private void LoadSelectedRecordingState()
    {
        StopPlayback();
        StartWaveformLoad();
        ResetTrimToSelection();

        OnPropertyChanged(nameof(SelectedRecordingDurationSeconds));
        OnPropertyChanged(nameof(HasSelectedRecording));
        OnPropertyChanged(nameof(SelectedRecordingTitle));
        OnPropertyChanged(nameof(SelectedRecordingPath));
        OnPropertyChanged(nameof(SelectedRecordingMeta));
        RaiseAvailabilityChanged();
    }

    private void StartWaveformLoad()
    {
        var recording = SelectedRecording;
        var stamp = recording is null
            ? null
            : WaveformFileStamp.TryCreate(recording.AudioPath);
        CancellationTokenSource? previousCancellation;
        long version;

        lock (waveformGate)
        {
            version = ++waveformVersion;
            previousCancellation = waveformCancellation;
            waveformCancellation = null;
        }

        previousCancellation?.Cancel();

        if (stamp is null)
        {
            WaveformPeaks = [];
            IsWaveformLoading = false;
            lock (waveformGate)
            {
                waveformTask = Task.CompletedTask;
            }

            return;
        }

        lock (waveformGate)
        {
            if (waveformCache.TryGetValue(stamp.Value, out var cached))
            {
                WaveformPeaks = new ObservableCollection<double>(cached);
                IsWaveformLoading = false;
                waveformTask = Task.CompletedTask;
                return;
            }

            var nextCancellation = new CancellationTokenSource();
            waveformCancellation = nextCancellation;
            WaveformPeaks = [];
            IsWaveformLoading = true;
            waveformTask = LoadWaveformAsync(
                recording!.AudioPath,
                stamp.Value,
                version,
                nextCancellation);
        }
    }

    private async Task LoadWaveformAsync(
        string audioPath,
        WaveformFileStamp stamp,
        long version,
        CancellationTokenSource cancellation)
    {
        var cancellationToken = cancellation.Token;
        Exception? failure = null;
        IReadOnlyList<double>? peaks = null;
        try
        {
            peaks = await Task.Run(
                    () => waveformReader(audioPath, cancellationToken),
                    cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ReleaseWaveformCancellation(cancellation);
            return;
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        dispatch(() =>
        {
            if (disposed || cancellationToken.IsCancellationRequested)
            {
                ReleaseWaveformCancellation(cancellation);
                return;
            }

            lock (waveformGate)
            {
                if (version != waveformVersion || !ReferenceEquals(waveformCancellation, cancellation))
                {
                    return;
                }

                waveformCancellation = null;
                cancellation.Dispose();
                if (failure is null && peaks is not null)
                {
                    AddWaveformToCache(stamp, peaks);
                }
            }

            IsWaveformLoading = false;
            if (failure is null && peaks is not null)
            {
                WaveformPeaks = new ObservableCollection<double>(peaks);
            }
            else
            {
                WaveformPeaks = [];
                RaiseNotification(
                    PlaybackNotificationKind.Error,
                    F("CouldNotReadWaveform", failure?.Message ?? L("AudioFileCouldNotBePlayed")));
            }
        });
    }

    private void ReleaseWaveformCancellation(CancellationTokenSource cancellation)
    {
        lock (waveformGate)
        {
            if (ReferenceEquals(waveformCancellation, cancellation))
            {
                waveformCancellation = null;
            }
        }

        cancellation.Dispose();
    }

    private void AddWaveformToCache(WaveformFileStamp stamp, IReadOnlyList<double> peaks)
    {
        if (waveformCache.ContainsKey(stamp))
        {
            return;
        }

        waveformCache[stamp] = peaks.ToArray();
        waveformCacheOrder.Enqueue(stamp);
        while (waveformCacheOrder.Count > WaveformCacheCapacity)
        {
            waveformCache.Remove(waveformCacheOrder.Dequeue());
        }
    }

    private void ResetTrimToSelection()
    {
        normalizingTrimRange = true;
        var fullRange = AudioTrimRange.Full(SelectedRecordingDurationSeconds);
        TrimStartSeconds = fullRange.StartSeconds;
        TrimEndSeconds = fullRange.EndSeconds;
        normalizingTrimRange = false;
        SetPlaybackPositionFromPlayer(0);
        RaiseTrimStateChanged();
    }

    private void NormalizeTrimRange()
    {
        if (normalizingTrimRange)
        {
            return;
        }

        normalizingTrimRange = true;
        var range = AudioTrimRange.Normalize(
            TrimStartSeconds,
            TrimEndSeconds,
            SelectedRecordingDurationSeconds);
        TrimStartSeconds = range.StartSeconds;
        TrimEndSeconds = range.EndSeconds;
        normalizingTrimRange = false;
        RaiseTrimStateChanged();
    }

    private void RaiseTrimStateChanged()
    {
        OnPropertyChanged(nameof(CurrentTrimRange));
        OnPropertyChanged(nameof(TrimRangeValueText));
        OnPropertyChanged(nameof(TrimRangeText));
        OnPropertyChanged(nameof(HasActiveTrim));
        OnPropertyChanged(nameof(CanSaveTrimmedCopy));
        OnPropertyChanged(nameof(CanPreviewTrimRange));
        SaveTrimmedCopyCommand.NotifyCanExecuteChanged();
        PreviewTrimRangeCommand.NotifyCanExecuteChanged();
    }

    private void RaiseAvailabilityChanged()
    {
        OnPropertyChanged(nameof(CanPlaySelected));
        OnPropertyChanged(nameof(CanSeek));
        OnPropertyChanged(nameof(CanSaveTrimmedCopy));
        OnPropertyChanged(nameof(CanPreviewTrimRange));
        TogglePlaybackCommand.NotifyCanExecuteChanged();
        ResetTrimCommand.NotifyCanExecuteChanged();
        SaveTrimmedCopyCommand.NotifyCanExecuteChanged();
        PreviewTrimRangeCommand.NotifyCanExecuteChanged();
        JumpToSegmentCommand.NotifyCanExecuteChanged();
    }

    private bool CanTogglePlayback() => IsPlaying || CanPlaySelected;
    private bool CanResetTrim() => HasSelectedRecording;
    private bool CanSaveTrim() => CanSaveTrimmedCopy;
    private bool CanPreviewActiveTrim() => CanPreviewTrimRange;
    private bool CanJumpToSegment(TranscriptSegment? segment) => CanSeek && segment?.StartTime is not null;

    public void SyncPlaybackPosition()
    {
        UpdatePlaybackPosition(playbackEngine.Position.TotalSeconds);
    }

    private void OnPlaybackTimerTick(object? sender, EventArgs e)
    {
        SyncPlaybackPosition();
    }

    private void UpdatePlaybackPosition(double positionSeconds)
    {
        if (activeTrimPreviewEndSeconds is double trimEnd
            && double.IsFinite(positionSeconds)
            && positionSeconds >= trimEnd)
        {
            CompleteTrimPreview(trimEnd);
            return;
        }

        SetPlaybackPositionFromPlayer(positionSeconds);
    }

    private void CompleteTrimPreview(double trimEndSeconds)
    {
        activeTrimPreviewEndSeconds = null;
        playbackEngine.Pause();
        playbackEngine.Position = TimeSpan.FromSeconds(trimEndSeconds);
        playbackTimer.Stop();
        IsPlaying = false;
        SetPlaybackPositionFromPlayer(trimEndSeconds);
        RaiseNotification(PlaybackNotificationKind.Status, L("TrimPreviewFinished"));
    }

    private void OnMediaOpened(object? sender, EventArgs e)
    {
        playbackEngine.SpeedRatio = PlaybackSpeed;
        playbackEngine.Position = TimeSpan.FromSeconds(Math.Clamp(
            PlaybackPositionSeconds,
            0,
            SelectedRecordingDurationSeconds));
    }

    private void OnMediaEnded(object? sender, EventArgs e)
    {
        playbackTimer.Stop();
        var wasPreviewingTrim = activeTrimPreviewEndSeconds is not null;
        var finalPosition = activeTrimPreviewEndSeconds
            ?? SelectedRecordingDurationSeconds;
        activeTrimPreviewEndSeconds = null;
        IsPlaying = false;
        SetPlaybackPositionFromPlayer(finalPosition);
        RaiseNotification(
            PlaybackNotificationKind.Status,
            L(wasPreviewingTrim ? "TrimPreviewFinished" : "PlaybackFinished"));
    }

    private void OnMediaFailed(object? sender, string errorMessage)
    {
        var message = string.IsNullOrWhiteSpace(errorMessage)
            ? L("AudioFileCouldNotBePlayed")
            : errorMessage;
        StopPlayback(resetPosition: false);
        RaiseNotification(PlaybackNotificationKind.Error, F("PlaybackFailed", message));
    }

    private void SetPlaybackPositionFromPlayer(double value)
    {
        updatingPlaybackPosition = true;
        PlaybackPositionSeconds = double.IsFinite(value)
            ? Math.Clamp(value, 0, SelectedRecordingDurationSeconds)
            : 0;
        updatingPlaybackPosition = false;
        OnPropertyChanged(nameof(PlaybackPositionText));
    }

    private void RaiseNotification(
        PlaybackNotificationKind kind,
        string message,
        string? outputPath = null)
    {
        var args = new PlaybackNotificationEventArgs(kind, message, outputPath);
        var handlers = NotificationRaised?.GetInvocationList();
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.Cast<EventHandler<PlaybackNotificationEventArgs>>())
        {
            try
            {
                handler(this, args);
            }
            catch
            {
                // Presentation observers must not corrupt playback state.
            }
        }
    }

    private void RaisePlaybackSpeedPreferenceChanged(double value)
    {
        var args = new PlaybackSpeedChangedEventArgs(value);
        var handlers = PlaybackSpeedPreferenceChanged?.GetInvocationList();
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.Cast<EventHandler<PlaybackSpeedChangedEventArgs>>())
        {
            try
            {
                handler(this, args);
            }
            catch
            {
                // Settings observers are outside the playback state machine.
            }
        }
    }

    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(PlayButtonText));
        OnPropertyChanged(nameof(PlaybackPositionText));
        OnPropertyChanged(nameof(TrimRangeValueText));
        OnPropertyChanged(nameof(TrimRangeText));
        OnPropertyChanged(nameof(SelectedRecordingTitle));
        OnPropertyChanged(nameof(SelectedRecordingPath));
        OnPropertyChanged(nameof(SelectedRecordingMeta));
    }

    private static bool IsValidPlaybackSpeed(double value)
    {
        return double.IsFinite(value) && value is >= 0.25 and <= 4;
    }

    private static bool NearlyEqual(double left, double right)
    {
        return Math.Abs(left - right) < 0.000_001;
    }

    private static string FormatDuration(double seconds)
    {
        var duration = TimeSpan.FromSeconds(double.IsFinite(seconds) ? Math.Max(0, seconds) : 0);
        return duration.TotalHours >= 1
            ? duration.ToString(@"hh\:mm\:ss")
            : duration.ToString(@"mm\:ss");
    }

    private static string L(string key) => LocalizationService.Current.Get(key);

    private static string F(string key, params object?[] arguments) =>
        LocalizationService.Current.Format(key, arguments);

    private static Action<Action> CreateDispatcherDispatch()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        return action =>
        {
            if (dispatcher is null || dispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                _ = dispatcher.BeginInvoke(action, DispatcherPriority.Background);
            }
        };
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        StopPlayback();
        disposed = true;
        CancellationTokenSource? activeWaveformCancellation;
        lock (waveformGate)
        {
            waveformVersion += 1;
            activeWaveformCancellation = waveformCancellation;
            waveformCancellation = null;
            waveformTask = Task.CompletedTask;
            waveformCache.Clear();
            waveformCacheOrder.Clear();
        }

        activeWaveformCancellation?.Cancel();
        activeWaveformCancellation?.Dispose();
        playbackTimer.Tick -= OnPlaybackTimerTick;
        playbackEngine.MediaOpened -= OnMediaOpened;
        playbackEngine.MediaEnded -= OnMediaEnded;
        playbackEngine.MediaFailed -= OnMediaFailed;
        playbackEngine.Dispose();
    }

    private readonly record struct WaveformFileStamp(
        string Path,
        long Length,
        DateTime LastWriteTimeUtc)
    {
        public static WaveformFileStamp? TryCreate(string path)
        {
            try
            {
                var file = new FileInfo(path);
                file.Refresh();
                return file.Exists
                    ? new WaveformFileStamp(file.FullName, file.Length, file.LastWriteTimeUtc)
                    : null;
            }
            catch (Exception exception) when (
                exception is IOException or
                UnauthorizedAccessException or
                ArgumentException or
                NotSupportedException)
            {
                return null;
            }
        }
    }
}
