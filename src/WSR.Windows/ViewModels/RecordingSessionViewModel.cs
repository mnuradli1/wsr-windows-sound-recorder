using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using WSR.Core.Models;
using WSR.Services.Audio;
using WSR.Services.Recording;
using WSR.Windows.Services;

namespace WSR.Windows.ViewModels;

/// <summary>
/// Presentation state for the durable recording coordinator. The root view
/// model composes this child and may forward properties for legacy bindings;
/// lifecycle state itself has a single owner here.
/// </summary>
public sealed partial class RecordingSessionViewModel : ObservableObject, IDisposable
{
    private readonly RecordingSessionCoordinator coordinator;
    private readonly IAudioRecorder recorder;
    private readonly Action<Action> dispatch;
    private readonly DispatcherTimer elapsedTimer;
    private DateTimeOffset lastSignalAt = DateTimeOffset.UtcNow;
    private bool disposed;

    [ObservableProperty]
    private RecordingSessionSnapshot snapshot;

    [ObservableProperty]
    private float microphoneLevel;

    [ObservableProperty]
    private float systemLevel;

    [ObservableProperty]
    private string elapsedText = "00:00";

    [ObservableProperty]
    private string silenceStatusText = LocalizationService.Current.Get("SilenceDetectionOff");

    [ObservableProperty]
    private bool enableSilenceDetection;

    [ObservableProperty]
    private double silenceThreshold = 0.02;

    [ObservableProperty]
    private AudioDeviceReadiness microphoneReadiness = AudioDeviceReadiness.Ready;

    public RecordingSessionViewModel(
        RecordingSessionCoordinator coordinator,
        IAudioRecorder recorder,
        Action<Action>? dispatch = null)
    {
        this.coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        this.recorder = recorder ?? throw new ArgumentNullException(nameof(recorder));
        this.dispatch = dispatch ?? CreateDispatcher();
        snapshot = coordinator.Snapshot;
        LiveWaveformPeaks = [];
        elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        elapsedTimer.Tick += OnElapsedTimerTick;
        recorder.SourceLevelUpdated += OnSourceLevelUpdated;
        coordinator.LowDiskSpaceWarning += OnCoordinatorLowDiskSpaceWarning;
        coordinator.AutoPaused += OnCoordinatorAutoPaused;
        coordinator.SegmentRotated += OnCoordinatorSegmentRotated;
    }

    public event Action<long>? LowDiskSpaceWarning;
    public event Action<RecordingSessionSnapshot, string>? AutoPaused;
    public event Action<RecordingSessionSnapshot>? SegmentRotated;

    public bool IsRecording => Snapshot.State is
        RecordingSessionCoordinatorState.Capturing or
        RecordingSessionCoordinatorState.Paused;

    public bool IsPaused => Snapshot.State == RecordingSessionCoordinatorState.Paused;
    public RecordingPauseReason? PauseReason => Snapshot.PauseReason;
    public TimeSpan CurrentDuration => coordinator.CurrentDuration;
    public ObservableCollection<double> LiveWaveformPeaks { get; }
    public double MeterOpacity => IsRecording ? 1 : 0.58;
    public string MicrophoneStatus => !MicrophoneReadiness.CanRecord || MicrophoneReadiness.IsWarning
        ? L("StatusMutedInWindows")
        : L(IsPaused
            ? "StatusPausedLower"
            : IsRecording && MicrophoneLevel < 0.02f
                ? "StatusNoSignal"
                : IsRecording
                    ? "StatusSignalDetected"
                    : "StatusIdle");
    public string SystemStatus => L(IsPaused
        ? "StatusPausedLower"
        : IsRecording && SystemLevel < 0.02f
            ? "StatusNoSignal"
            : IsRecording
                ? "StatusCapturingAudio"
                : "StatusIdle");

    public string? ActiveSegmentPath => coordinator.Snapshot.ActiveSegmentPath;

    public async Task<RecordingSessionSnapshot> StartAsync(
        AudioSource source,
        AudioCaptureOptions options,
        CancellationToken cancellationToken = default)
    {
        LiveWaveformPeaks.Clear();
        lastSignalAt = DateTimeOffset.UtcNow;
        return await RunSnapshotOperationAsync(
            () => coordinator.StartAsync(source, options, cancellationToken));
    }

    public async Task<RecordingSessionSnapshot> PauseAsync(
        RecordingPauseReason reason,
        CancellationToken cancellationToken = default)
    {
        return await RunSnapshotOperationAsync(
            () => coordinator.PauseAsync(reason, cancellationToken));
    }

    public async Task<RecordingSessionSnapshot> ResumeAsync(
        CancellationToken cancellationToken = default)
    {
        return await RunSnapshotOperationAsync(
            () => coordinator.ResumeAsync(cancellationToken));
    }

    public async Task<RecordingSessionSnapshot> RotateSegmentAsync(
        RecordingPauseReason reason = RecordingPauseReason.DeviceChange,
        CancellationToken cancellationToken = default)
    {
        return await RunSnapshotOperationAsync(
            () => coordinator.RotateSegmentAsync(reason, cancellationToken));
    }

    public async Task<RecordingStopResult> StopAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await coordinator.StopAsync(cancellationToken);
            Snapshot = coordinator.Snapshot;
            return result;
        }
        catch
        {
            Snapshot = coordinator.Snapshot;
            throw;
        }
    }

    public async Task<RecordingSessionPreservationResult> PreserveFailedSessionAsync(
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await coordinator.PreserveFailedSessionAsync(note, cancellationToken);
            Snapshot = coordinator.Snapshot;
            return result;
        }
        catch
        {
            Snapshot = coordinator.Snapshot;
            throw;
        }
    }

    public void RefreshDuration()
    {
        ElapsedText = FormatDuration(coordinator.CurrentDuration);
        OnPropertyChanged(nameof(CurrentDuration));
    }

    public void ConfigurePresentation(
        bool silenceDetectionEnabled,
        double threshold,
        AudioDeviceReadiness readiness)
    {
        EnableSilenceDetection = silenceDetectionEnabled;
        SilenceThreshold = double.IsFinite(threshold) ? Math.Clamp(threshold, 0, 1) : 0.02;
        MicrophoneReadiness = readiness;
        UpdateSilenceStatus();
        RefreshPresentationState();
    }

    public void RefreshLocalization()
    {
        UpdateSilenceStatus();
        RefreshPresentationState();
    }

    partial void OnSnapshotChanged(RecordingSessionSnapshot value)
    {
        OnPropertyChanged(nameof(IsRecording));
        OnPropertyChanged(nameof(IsPaused));
        OnPropertyChanged(nameof(PauseReason));
        OnPropertyChanged(nameof(CurrentDuration));
        if (IsRecording && !IsPaused)
        {
            elapsedTimer.Start();
        }
        else
        {
            elapsedTimer.Stop();
            MicrophoneLevel = 0;
            SystemLevel = 0;
        }

        if (!IsRecording)
        {
            ElapsedText = "00:00";
        }

        UpdateSilenceStatus();
        RefreshPresentationState();
    }

    private async Task<RecordingSessionSnapshot> RunSnapshotOperationAsync(
        Func<Task<RecordingSessionSnapshot>> operation)
    {
        try
        {
            Snapshot = await operation();
            return Snapshot;
        }
        catch
        {
            Snapshot = coordinator.Snapshot;
            throw;
        }
    }

    partial void OnMicrophoneLevelChanged(float value) => OnPropertyChanged(nameof(MicrophoneStatus));

    partial void OnSystemLevelChanged(float value) => OnPropertyChanged(nameof(SystemStatus));

    partial void OnMicrophoneReadinessChanged(AudioDeviceReadiness value) =>
        OnPropertyChanged(nameof(MicrophoneStatus));

    partial void OnEnableSilenceDetectionChanged(bool value) => UpdateSilenceStatus();

    private void OnSourceLevelUpdated(AudioSignalChannel channel, float level)
    {
        dispatch(() =>
        {
            if (disposed || !IsRecording || IsPaused)
            {
                return;
            }

            if (channel == AudioSignalChannel.Microphone)
            {
                MicrophoneLevel = level;
            }
            else if (channel == AudioSignalChannel.System)
            {
                SystemLevel = level;
            }

            UpdateSilenceStatus();
        });
    }

    private void OnElapsedTimerTick(object? sender, EventArgs e)
    {
        RefreshDuration();
        UpdateSilenceStatus();
        if (!IsRecording || IsPaused)
        {
            return;
        }

        LiveWaveformPeaks.Add(Math.Clamp(Math.Max(MicrophoneLevel, SystemLevel), 0, 1));
        while (LiveWaveformPeaks.Count > 96)
        {
            LiveWaveformPeaks.RemoveAt(0);
        }
    }

    private void UpdateSilenceStatus()
    {
        if (!EnableSilenceDetection || !IsRecording || IsPaused)
        {
            SilenceStatusText = L(EnableSilenceDetection ? "ListeningForSilence" : "SilenceDetectionOff");
            return;
        }

        var max = Math.Max(MicrophoneLevel, SystemLevel);
        if (max >= SilenceThreshold)
        {
            lastSignalAt = DateTimeOffset.UtcNow;
            SilenceStatusText = L("SignalActive");
            return;
        }

        var quietFor = DateTimeOffset.UtcNow - lastSignalAt;
        SilenceStatusText = quietFor.TotalSeconds >= 5
            ? F("SilenceDetectedSeconds", quietFor.TotalSeconds)
            : L("ListeningForSilence");
    }

    private void RefreshPresentationState()
    {
        OnPropertyChanged(nameof(MeterOpacity));
        OnPropertyChanged(nameof(MicrophoneStatus));
        OnPropertyChanged(nameof(SystemStatus));
    }

    private static Action<Action> CreateDispatcher()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        return action =>
        {
            if (dispatcher is null || dispatcher.CheckAccess())
            {
                action();
            }
            else if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            {
                dispatcher.BeginInvoke(action, DispatcherPriority.Background);
            }
        };
    }

    private static string FormatDuration(TimeSpan value) =>
        value.TotalHours >= 1
            ? $"{(int)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}"
            : $"{value.Minutes:00}:{value.Seconds:00}";

    private void OnCoordinatorLowDiskSpaceWarning(long availableBytes)
    {
        dispatch(() =>
        {
            if (!disposed)
            {
                LowDiskSpaceWarning?.Invoke(availableBytes);
            }
        });
    }

    private void OnCoordinatorAutoPaused(RecordingSessionSnapshot pausedSnapshot, string message)
    {
        dispatch(() =>
        {
            if (disposed)
            {
                return;
            }

            Snapshot = pausedSnapshot;
            AutoPaused?.Invoke(pausedSnapshot, message);
        });
    }

    private void OnCoordinatorSegmentRotated(RecordingSessionSnapshot rotatedSnapshot)
    {
        dispatch(() =>
        {
            if (disposed)
            {
                return;
            }

            Snapshot = rotatedSnapshot;
            SegmentRotated?.Invoke(rotatedSnapshot);
        });
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        elapsedTimer.Stop();
        elapsedTimer.Tick -= OnElapsedTimerTick;
        recorder.SourceLevelUpdated -= OnSourceLevelUpdated;
        coordinator.LowDiskSpaceWarning -= OnCoordinatorLowDiskSpaceWarning;
        coordinator.AutoPaused -= OnCoordinatorAutoPaused;
        coordinator.SegmentRotated -= OnCoordinatorSegmentRotated;
        coordinator.Dispose();
        GC.SuppressFinalize(this);
    }

    private static string L(string key) => LocalizationService.Current.Get(key);

    private static string F(string key, params object?[] args) =>
        LocalizationService.Current.Format(key, args);
}
