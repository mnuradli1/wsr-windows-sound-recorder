using System.IO;
using System.Text;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.Audio;
using WSR.Services.Recording;
using WSR.Windows.Services;
using WSR.Windows.ViewModels;

namespace WSR.Windows.Tests;

public sealed class RecordingSessionViewModelTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        $"wsr-recording-session-view-model-tests-{Guid.NewGuid():N}");

    [Fact]
    public async Task StartPauseResumeStop_ProjectsCoordinatorStateAndActiveDuration()
    {
        var context = CreateContext();
        using var viewModel = new RecordingSessionViewModel(context.Coordinator, context.Recorder, action => action());
        var changed = new List<string>();
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is not null)
            {
                changed.Add(args.PropertyName);
            }
        };

        var started = await viewModel.StartAsync(
            AudioSource.Microphone,
            new AudioCaptureOptions { MicrophoneDeviceId = "test-microphone" });

        Assert.Equal(RecordingSessionCoordinatorState.Capturing, started.State);
        Assert.Equal(started, viewModel.Snapshot);
        Assert.True(viewModel.IsRecording);
        Assert.False(viewModel.IsPaused);
        Assert.Null(viewModel.PauseReason);
        Assert.Equal(1, context.Recorder.StartCount);
        Assert.Equal("test-microphone", context.Recorder.LastOptions?.MicrophoneDeviceId);
        Assert.Single(context.Store.LoadAll());

        context.Clock.Advance(TimeSpan.FromSeconds(4));
        viewModel.RefreshDuration();
        Assert.Equal(TimeSpan.FromSeconds(4), viewModel.CurrentDuration);
        Assert.Contains(nameof(RecordingSessionViewModel.CurrentDuration), changed);

        var paused = await viewModel.PauseAsync(RecordingPauseReason.SystemSleep);

        Assert.Equal(RecordingSessionCoordinatorState.Paused, paused.State);
        Assert.True(viewModel.IsRecording);
        Assert.True(viewModel.IsPaused);
        Assert.Equal(RecordingPauseReason.SystemSleep, viewModel.PauseReason);
        Assert.Equal(TimeSpan.FromSeconds(4), viewModel.CurrentDuration);
        Assert.Equal(1, context.Recorder.StopCount);
        var pausedManifest = Assert.Single(context.Store.LoadAll());
        Assert.Equal(RecordingPauseReason.SystemSleep, pausedManifest.PauseReason);
        Assert.Single(pausedManifest.CompletedSegments);
        Assert.Null(pausedManifest.ActiveSegment);

        context.Clock.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal(TimeSpan.FromSeconds(4), viewModel.CurrentDuration);

        var resumed = await viewModel.ResumeAsync();

        Assert.Equal(RecordingSessionCoordinatorState.Capturing, resumed.State);
        Assert.True(viewModel.IsRecording);
        Assert.False(viewModel.IsPaused);
        Assert.Null(viewModel.PauseReason);
        Assert.Equal(2, context.Recorder.StartCount);

        context.Clock.Advance(TimeSpan.FromSeconds(2));
        var result = await viewModel.StopAsync();

        Assert.Equal(TimeSpan.FromSeconds(6), result.ActiveDuration);
        Assert.Equal(2, result.SegmentCount);
        Assert.Equal(RecordingSessionCoordinatorState.Idle, viewModel.Snapshot.State);
        Assert.False(viewModel.IsRecording);
        Assert.False(viewModel.IsPaused);
        Assert.Null(viewModel.PauseReason);
        Assert.Equal(TimeSpan.Zero, viewModel.CurrentDuration);
        Assert.Empty(context.Store.LoadAll());
        Assert.True(File.Exists(result.Recording.AudioPath));
        Assert.True(File.Exists(result.Recording.MetadataPath));
        Assert.Contains(nameof(RecordingSessionViewModel.IsRecording), changed);
        Assert.Contains(nameof(RecordingSessionViewModel.IsPaused), changed);
        Assert.Contains(nameof(RecordingSessionViewModel.PauseReason), changed);
    }

    [Fact]
    public async Task PreserveFailedSession_LeavesSystemSleepManifestRecoverableAndResetsViewModel()
    {
        var context = CreateContext();
        using var viewModel = new RecordingSessionViewModel(context.Coordinator, context.Recorder, action => action());
        await viewModel.StartAsync(AudioSource.Microphone, new AudioCaptureOptions());
        context.Clock.Advance(TimeSpan.FromSeconds(3));
        await viewModel.PauseAsync(RecordingPauseReason.SystemSleep);
        context.Clock.Advance(TimeSpan.FromHours(1));

        var result = await viewModel.PreserveFailedSessionAsync("App exited while the PC was asleep");

        Assert.True(result.ManifestPreserved);
        Assert.NotNull(result.ManifestPath);
        Assert.True(File.Exists(result.ManifestPath));
        Assert.Equal(RecordingSessionCoordinatorState.Failed, result.PreservedSnapshot.State);
        Assert.Equal(RecordingPauseReason.SystemSleep, result.PreservedSnapshot.PauseReason);
        Assert.Equal(TimeSpan.FromSeconds(3), result.PreservedSnapshot.ActiveDuration);
        Assert.Equal(RecordingSessionCoordinatorState.Idle, viewModel.Snapshot.State);
        Assert.False(viewModel.IsRecording);
        Assert.Equal(TimeSpan.Zero, viewModel.CurrentDuration);

        var manifest = Assert.Single(context.Store.LoadAll());
        Assert.Equal(RecordingPauseReason.SystemSleep, manifest.PauseReason);
        Assert.Equal(3, manifest.AccumulatedActiveDuration, precision: 6);
        Assert.Contains("App exited while the PC was asleep", manifest.RecoveryNote);
        var segment = Assert.Single(manifest.CompletedSegments);
        Assert.True(File.Exists(Path.Combine(context.Folder, segment.FileName)));
    }

    [Fact]
    public async Task FailedPause_RefreshesSnapshotAndKeepsArtifactsForRecovery()
    {
        var context = CreateContext();
        using var viewModel = new RecordingSessionViewModel(context.Coordinator, context.Recorder, action => action());
        await viewModel.StartAsync(AudioSource.Microphone, new AudioCaptureOptions());
        context.Clock.Advance(TimeSpan.FromSeconds(2));
        context.Recorder.StopException = new IOException("synthetic device finalization failure");

        var failure = await Assert.ThrowsAsync<RecordingSessionOperationException>(
            () => viewModel.PauseAsync(RecordingPauseReason.Manual));

        Assert.True(failure.RecoveryFilesPreserved);
        Assert.Equal(context.Coordinator.Snapshot, viewModel.Snapshot);
        Assert.Equal(RecordingSessionCoordinatorState.Failed, viewModel.Snapshot.State);
        Assert.False(viewModel.IsRecording);
        Assert.Equal(TimeSpan.FromSeconds(2), viewModel.CurrentDuration);
        var manifest = Assert.Single(context.Store.LoadAll());
        Assert.Contains("synthetic device finalization failure", manifest.RecoveryNote);
        var segment = Assert.Single(manifest.CompletedSegments);
        Assert.True(File.Exists(Path.Combine(context.Folder, segment.FileName)));

        context.Recorder.StopException = null;
        var preserved = await viewModel.PreserveFailedSessionAsync("Retained after pause failure");
        Assert.True(preserved.ManifestPreserved);
        Assert.Equal(RecordingSessionCoordinatorState.Idle, viewModel.Snapshot.State);
    }

    [Fact]
    public async Task SourceLevelsAndPresentationState_AreOwnedByChildAndResetWhenPaused()
    {
        LocalizationService.Current.Apply(AppLanguagePreference.English);
        var context = CreateContext();
        using var viewModel = new RecordingSessionViewModel(
            context.Coordinator,
            context.Recorder,
            action => action());
        viewModel.ConfigurePresentation(
            silenceDetectionEnabled: true,
            threshold: 0.1,
            AudioDeviceReadiness.Ready);
        await viewModel.StartAsync(AudioSource.Microphone, new AudioCaptureOptions());

        context.Recorder.EmitLevel(AudioSignalChannel.Microphone, 0.7f);
        context.Recorder.EmitLevel(AudioSignalChannel.System, 0.4f);

        Assert.Equal(0.7f, viewModel.MicrophoneLevel);
        Assert.Equal(0.4f, viewModel.SystemLevel);
        Assert.Equal("Signal active", viewModel.SilenceStatusText);
        Assert.Equal(1, viewModel.MeterOpacity);

        await viewModel.PauseAsync(RecordingPauseReason.Manual);

        Assert.Equal(0, viewModel.MicrophoneLevel);
        Assert.Equal(0, viewModel.SystemLevel);
        Assert.Equal("Paused", viewModel.MicrophoneStatus);
        Assert.Equal("Paused", viewModel.SystemStatus);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private TestContext CreateContext()
    {
        var folder = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var recorder = new TinyWaveRecorder();
        var library = new RecordingLibrary(folder);
        var store = new RecordingSessionManifestStore(folder);
        var clock = new ManualTimeProvider(
            new DateTimeOffset(2026, 7, 15, 9, 0, 0, TimeSpan.Zero));
        var coordinator = new RecordingSessionCoordinator(
            recorder,
            library,
            store,
            clock,
            recordingNameFactory: _ => "View-model lifecycle");
        return new TestContext(folder, recorder, store, clock, coordinator);
    }

    private sealed record TestContext(
        string Folder,
        TinyWaveRecorder Recorder,
        RecordingSessionManifestStore Store,
        ManualTimeProvider Clock,
        RecordingSessionCoordinator Coordinator);

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset currentUtcNow = utcNow;
        private long timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override DateTimeOffset GetUtcNow() => currentUtcNow;
        public override long GetTimestamp() => timestamp;

        public void Advance(TimeSpan duration)
        {
            currentUtcNow += duration;
            timestamp += duration.Ticks;
        }
    }

    private sealed class TinyWaveRecorder : IAudioRecorder
    {
        public bool IsRecording { get; private set; }
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }
        public AudioCaptureOptions? LastOptions { get; private set; }
        public Exception? StopException { get; set; }

        public void EmitLevel(AudioSignalChannel channel, float level) =>
            SourceLevelUpdated?.Invoke(channel, level);

        public event Action<float>? LevelUpdated;
        public event Action<AudioSignalChannel, float>? SourceLevelUpdated;
        public event Action<AudioCaptureFault>? CaptureFaulted
        {
            add { }
            remove { }
        }

        public Task StartAsync(
            AudioSource source,
            string outputPath,
            AudioCaptureOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsRecording)
            {
                throw new InvalidOperationException("The fake recorder is already capturing.");
            }

            Assert.Equal(AudioSource.Microphone, source);
            StartCount += 1;
            LastOptions = options;
            IsRecording = true;
            WriteTinyWave(outputPath);
            LevelUpdated?.Invoke(0.25f);
            SourceLevelUpdated?.Invoke(AudioSignalChannel.Microphone, 0.25f);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            _ = cancellationToken;
            if (!IsRecording)
            {
                return Task.CompletedTask;
            }

            StopCount += 1;
            IsRecording = false;
            LevelUpdated?.Invoke(0);
            SourceLevelUpdated?.Invoke(AudioSignalChannel.Microphone, 0);
            return StopException is null
                ? Task.CompletedTask
                : Task.FromException(StopException);
        }

        private static void WriteTinyWave(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
            const short channelCount = 1;
            const int sampleRate = 8000;
            const short bitsPerSample = 16;
            const int sampleCount = 160;
            const int dataLength = sampleCount * bitsPerSample / 8;
            const int byteRate = sampleRate * channelCount * bitsPerSample / 8;
            const short blockAlign = channelCount * bitsPerSample / 8;
            using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: false);
            writer.Write(Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(36 + dataLength);
            writer.Write(Encoding.ASCII.GetBytes("WAVE"));
            writer.Write(Encoding.ASCII.GetBytes("fmt "));
            writer.Write(16);
            writer.Write((short)1);
            writer.Write(channelCount);
            writer.Write(sampleRate);
            writer.Write(byteRate);
            writer.Write(blockAlign);
            writer.Write(bitsPerSample);
            writer.Write(Encoding.ASCII.GetBytes("data"));
            writer.Write(dataLength);
            writer.Write(new byte[dataLength]);
        }
    }
}
