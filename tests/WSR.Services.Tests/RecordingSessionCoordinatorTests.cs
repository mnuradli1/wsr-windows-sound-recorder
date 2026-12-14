using NAudio.Wave;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.Audio;
using WSR.Services.Recording;

namespace WSR.Services.Tests;

public sealed class RecordingSessionCoordinatorTests : IDisposable
{
    private static readonly Guid SessionId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid FinalRecordingId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        $"wsr-coordinator-tests-{Guid.NewGuid():N}");
    private readonly ManualTimeProvider clock = new(
        new DateTimeOffset(2026, 7, 14, 9, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task StopAsync_FinalizesActiveSessionAndCleansOnlyAfterCommit()
    {
        var context = CreateContext();
        await context.Coordinator.StartAsync(AudioSource.Microphone, "Daily planning");
        var activeManifest = Assert.Single(context.Store.LoadAll());
        var segmentPath = Path.Combine(root, activeManifest.ActiveSegment!.FileName);
        Assert.True(File.Exists(segmentPath));

        clock.Advance(TimeSpan.FromSeconds(7));
        var result = await context.Coordinator.StopAsync();

        Assert.Equal(SessionId, result.SessionId);
        Assert.Equal(FinalRecordingId, result.FinalRecordingId);
        Assert.Equal(FinalRecordingId, result.Recording.Id);
        Assert.Equal(TimeSpan.FromSeconds(7), result.ActiveDuration);
        Assert.Equal(7, result.Recording.DurationSeconds, precision: 6);
        Assert.Equal(1, result.SegmentCount);
        Assert.Empty(result.CleanupWarnings);
        Assert.Equal(RecordingSessionCoordinatorState.Idle, context.Coordinator.State);
        Assert.Empty(context.Store.LoadAll());
        Assert.False(File.Exists(segmentPath));
        Assert.True(File.Exists(result.Recording.AudioPath));
        Assert.True(File.Exists(result.Recording.MetadataPath));
    }

    [Fact]
    public async Task StopAsync_WhilePausedExcludesPauseAndFinalizationTime()
    {
        var context = CreateContext();
        await context.Coordinator.StartAsync(AudioSource.Microphone, "Paused session");
        clock.Advance(TimeSpan.FromSeconds(4));

        var paused = await context.Coordinator.PauseAsync(RecordingPauseReason.SystemSleep);
        var captureEndedAt = clock.GetUtcNow();
        clock.Advance(TimeSpan.FromMinutes(5));

        Assert.Equal(RecordingSessionCoordinatorState.Paused, paused.State);
        Assert.Equal(RecordingPauseReason.SystemSleep, paused.PauseReason);
        Assert.Equal(TimeSpan.FromSeconds(4), context.Coordinator.CurrentDuration);

        var result = await context.Coordinator.StopAsync();

        Assert.Equal(TimeSpan.FromSeconds(4), result.ActiveDuration);
        Assert.Equal(captureEndedAt, result.EndedAt);
        Assert.Equal(1, context.Recorder.StopCount);
    }

    [Fact]
    public async Task ManualResumeAsync_WaitsForSystemPauseFinalizationThenStartsNextSegment()
    {
        var context = CreateContext();
        await context.Coordinator.StartAsync(AudioSource.Microphone, "Sleep overlap");
        clock.Advance(TimeSpan.FromSeconds(3));
        context.Recorder.BlockNextStop();

        var pauseTask = context.Coordinator.PauseAsync(RecordingPauseReason.SystemSleep);
        await context.Recorder.StopEntered.WaitAsync(TimeSpan.FromSeconds(5));
        var resumeTask = context.Coordinator.ResumeAsync();
        clock.Advance(TimeSpan.FromMinutes(2));

        Assert.False(resumeTask.IsCompleted);
        Assert.Equal(TimeSpan.FromSeconds(3), context.Coordinator.CurrentDuration);

        context.Recorder.ReleaseBlockedStop();
        var paused = await pauseTask;
        var resumed = await resumeTask;

        Assert.Equal(RecordingPauseReason.SystemSleep, paused.PauseReason);
        Assert.Equal(RecordingSessionCoordinatorState.Capturing, resumed.State);
        Assert.Null(resumed.PauseReason);
        Assert.Equal(1, resumed.CompletedSegmentCount);
        Assert.True(resumed.HasActiveSegment);
        Assert.Equal(2, context.Recorder.StartCount);

        clock.Advance(TimeSpan.FromSeconds(2));
        var result = await context.Coordinator.StopAsync();
        Assert.Equal(TimeSpan.FromSeconds(5), result.ActiveDuration);
        Assert.Equal(2, result.SegmentCount);
    }

    [Fact]
    public async Task StopAsync_WhenMicSystemMixFailsPreservesManifestAndBothTracks()
    {
        var context = CreateContext();
        context.Recorder.StopException = new IOException("Synthetic mix failure");
        await context.Coordinator.StartAsync(AudioSource.MicAndSystem, "Important meeting");
        var startedManifest = Assert.Single(context.Store.LoadAll());
        var microphonePath = Path.Combine(root, startedManifest.ActiveSegment!.MicrophoneFileName!);
        var systemPath = Path.Combine(root, startedManifest.ActiveSegment.SystemFileName!);
        clock.Advance(TimeSpan.FromSeconds(6));

        var failure = await Assert.ThrowsAsync<RecordingSessionOperationException>(
            () => context.Coordinator.StopAsync());

        Assert.True(failure.RecoveryFilesPreserved);
        Assert.Equal(RecordingSessionCoordinatorState.Failed, context.Coordinator.State);
        Assert.True(File.Exists(microphonePath));
        Assert.True(File.Exists(systemPath));
        var preserved = Assert.Single(context.Store.LoadAll());
        Assert.Null(preserved.ActiveSegment);
        Assert.Single(preserved.CompletedSegments);
        Assert.Equal(6, preserved.AccumulatedActiveDuration, precision: 6);
        Assert.Contains("Synthetic mix failure", preserved.RecoveryNote);

        var detached = await context.Coordinator.PreserveFailedSessionAsync("Preserve after failed mix");
        Assert.True(detached.ManifestPreserved);
        Assert.Equal(SessionId, detached.SessionId);
        Assert.Equal(RecordingSessionCoordinatorState.Idle, context.Coordinator.State);
        Assert.True(File.Exists(microphonePath));
        Assert.True(File.Exists(systemPath));
        Assert.Single(context.Store.LoadAll());
    }

    [Fact]
    public async Task StopAsync_PersistsFinalRecordingIdBeforePublicationAttempt()
    {
        var context = CreateContext();
        await context.Coordinator.StartAsync(AudioSource.Microphone, "Blocked publication");
        clock.Advance(TimeSpan.FromSeconds(2));
        Directory.CreateDirectory(Path.Combine(root, $"recording-{FinalRecordingId:N}.json"));

        var failure = await Assert.ThrowsAsync<RecordingSessionOperationException>(
            () => context.Coordinator.StopAsync());

        Assert.True(failure.RecoveryFilesPreserved);
        var preserved = Assert.Single(context.Store.LoadAll());
        Assert.Equal(RecordingSessionState.Finalizing, preserved.State);
        Assert.Equal(FinalRecordingId, preserved.FinalRecordingId);
        Assert.Empty(context.Library.LoadRecordings());
        Assert.True(File.Exists(Path.Combine(root, $".recovered-{SessionId:N}.wav")));
        Assert.False(File.Exists(Path.Combine(root, preserved.CompletedSegments.Single().FileName)));
    }

    [Fact]
    public async Task StopAsync_SingleSegmentUsesAtomicMoveInsteadOfConcatenation()
    {
        Directory.CreateDirectory(root);
        var recorder = new TinyWaveRecorder();
        var library = new RecordingLibrary(root);
        var store = new RecordingSessionManifestStore(root);
        var concatenateCalls = 0;
        var coordinator = new RecordingSessionCoordinator(
            recorder,
            library,
            store,
            clock,
            sessionIdFactory: () => SessionId,
            finalRecordingIdFactory: () => FinalRecordingId,
            concatenateAsync: (_, _, _) =>
            {
                concatenateCalls++;
                throw new InvalidOperationException("Single-segment finalization must not concatenate.");
            });

        await coordinator.StartAsync(AudioSource.Microphone, "Single segment");
        clock.Advance(TimeSpan.FromSeconds(3));

        var result = await coordinator.StopAsync();

        Assert.Equal(0, concatenateCalls);
        Assert.True(File.Exists(result.Recording.AudioPath));
        Assert.Empty(store.LoadAll());
    }

    [Fact]
    public async Task StartAsync_WhenBothStartupTracksAreRemovedDeletesUnrecoverableManifest()
    {
        var context = CreateContext();
        context.Recorder.StartException = new InvalidOperationException("System device unavailable");
        context.Recorder.DeleteArtifactsOnStartFailure = true;

        var failure = await Assert.ThrowsAsync<RecordingSessionOperationException>(
            () => context.Coordinator.StartAsync(AudioSource.MicAndSystem, "Failed startup"));

        Assert.False(failure.RecoveryFilesPreserved);
        Assert.Null(failure.RecoveryManifestPath);
        Assert.Equal(RecordingSessionCoordinatorState.Idle, context.Coordinator.State);
        Assert.Empty(context.Store.LoadAll());
        Assert.Empty(Directory.EnumerateFiles(root, ".segment-*.wav"));
    }

    [Fact]
    public async Task StartAsync_WhenDiskSpaceIsLowDoesNotCreateSessionArtifacts()
    {
        Directory.CreateDirectory(root);
        var recorder = new TinyWaveRecorder();
        var store = new RecordingSessionManifestStore(root);
        var coordinator = new RecordingSessionCoordinator(
            recorder,
            new RecordingLibrary(root),
            store,
            clock,
            sessionIdFactory: () => SessionId,
            finalRecordingIdFactory: () => FinalRecordingId,
            availableFreeSpaceProvider: _ => RecordingSessionCoordinator.MinimumRecordingFreeSpaceBytes - 1);

        var failure = await Assert.ThrowsAsync<InsufficientRecordingSpaceException>(
            () => coordinator.StartAsync(AudioSource.Microphone, "Low disk"));

        Assert.Contains("256 MB", failure.Message, StringComparison.Ordinal);
        Assert.Equal(RecordingSessionCoordinator.MinimumRecordingFreeSpaceBytes - 1, failure.AvailableBytes);
        Assert.Equal(RecordingSessionCoordinatorState.Idle, coordinator.State);
        Assert.False(recorder.IsRecording);
        Assert.Empty(store.LoadAll());
        Assert.Empty(Directory.EnumerateFiles(root, ".segment-*.wav"));
    }

    [Fact]
    public async Task ResumeAsync_WhenDiskSpaceBecomesLowKeepsPausedSessionRecoverable()
    {
        Directory.CreateDirectory(root);
        var availableBytes = RecordingSessionCoordinator.MinimumRecordingFreeSpaceBytes;
        var recorder = new TinyWaveRecorder();
        var store = new RecordingSessionManifestStore(root);
        var coordinator = new RecordingSessionCoordinator(
            recorder,
            new RecordingLibrary(root),
            store,
            clock,
            sessionIdFactory: () => SessionId,
            finalRecordingIdFactory: () => FinalRecordingId,
            availableFreeSpaceProvider: _ => availableBytes);
        await coordinator.StartAsync(AudioSource.Microphone, "Low disk resume");
        clock.Advance(TimeSpan.FromSeconds(2));
        await coordinator.PauseAsync(RecordingPauseReason.Manual);
        availableBytes = RecordingSessionCoordinator.MinimumRecordingFreeSpaceBytes - 1;

        await Assert.ThrowsAsync<InsufficientRecordingSpaceException>(
            () => coordinator.ResumeAsync());

        Assert.Equal(RecordingSessionCoordinatorState.Paused, coordinator.State);
        Assert.False(recorder.IsRecording);
        var manifest = Assert.Single(store.LoadAll());
        Assert.Equal(RecordingSessionState.Capturing, manifest.State);
        Assert.Equal(RecordingPauseReason.Manual, manifest.PauseReason);
        Assert.Single(manifest.CompletedSegments);
    }

    [Fact]
    public async Task SegmentLimitReached_AutomaticallyRotatesToFreshSegmentWithoutStoppingSession()
    {
        var context = CreateContext();
        var rotated = new TaskCompletionSource<RecordingSessionSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Coordinator.SegmentRotated += snapshot => rotated.TrySetResult(snapshot);

        await context.Coordinator.StartAsync(AudioSource.Microphone, "Long meeting");
        clock.Advance(TimeSpan.FromMinutes(30));

        context.Recorder.TriggerSegmentLimitReached();
        var rotatedSnapshot = await rotated.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RecordingSessionCoordinatorState.Capturing, rotatedSnapshot.State);
        Assert.Equal(1, rotatedSnapshot.CompletedSegmentCount);
        Assert.True(rotatedSnapshot.HasActiveSegment);
        Assert.Equal(2, context.Recorder.StartCount);

        clock.Advance(TimeSpan.FromMinutes(10));
        var result = await context.Coordinator.StopAsync();
        Assert.Equal(2, result.SegmentCount);
        Assert.Equal(TimeSpan.FromMinutes(40), result.ActiveDuration);
    }

    [Fact]
    public async Task CheckDiskSpaceAsync_WarnsUnder1GBAndAutoPausesUnder256MB()
    {
        Directory.CreateDirectory(root);
        var availableBytes = 2L * 1024 * 1024 * 1024;
        var recorder = new TinyWaveRecorder();
        var store = new RecordingSessionManifestStore(root);
        using var coordinator = new RecordingSessionCoordinator(
            recorder,
            new RecordingLibrary(root),
            store,
            clock,
            sessionIdFactory: () => SessionId,
            finalRecordingIdFactory: () => FinalRecordingId,
            availableFreeSpaceProvider: _ => availableBytes);

        long? warnedBytes = null;
        string? autoPausedMessage = null;
        coordinator.LowDiskSpaceWarning += bytes => warnedBytes = bytes;
        coordinator.AutoPaused += (_, message) => autoPausedMessage = message;

        await coordinator.StartAsync(AudioSource.Microphone, "Disk guard test");
        clock.Advance(TimeSpan.FromSeconds(5));

        availableBytes = RecordingSessionCoordinator.LowDiskSpaceWarningBytes - 1;
        await coordinator.CheckDiskSpaceAsync();
        Assert.Equal(availableBytes, warnedBytes);
        Assert.Equal(RecordingSessionCoordinatorState.Capturing, coordinator.State);

        availableBytes = RecordingSessionCoordinator.MinimumRecordingFreeSpaceBytes - 1;
        await coordinator.CheckDiskSpaceAsync();
        Assert.NotNull(autoPausedMessage);
        Assert.Equal(RecordingSessionCoordinatorState.Paused, coordinator.State);
        Assert.Equal(RecordingPauseReason.LowDiskSpace, coordinator.Snapshot.PauseReason);
        Assert.False(recorder.IsRecording);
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
        catch
        {
            // Test cleanup must not hide the assertion result.
        }
    }

    private TestContext CreateContext()
    {
        Directory.CreateDirectory(root);
        var recorder = new TinyWaveRecorder();
        var library = new RecordingLibrary(root);
        var store = new RecordingSessionManifestStore(root);
        var coordinator = new RecordingSessionCoordinator(
            recorder,
            library,
            store,
            clock,
            sessionIdFactory: () => SessionId,
            finalRecordingIdFactory: () => FinalRecordingId);
        return new TestContext(recorder, library, store, coordinator);
    }

    private sealed record TestContext(
        TinyWaveRecorder Recorder,
        RecordingLibrary Library,
        RecordingSessionManifestStore Store,
        RecordingSessionCoordinator Coordinator);

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset utcNow;
        private long timestamp;

        public ManualTimeProvider(DateTimeOffset utcNow)
        {
            this.utcNow = utcNow;
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override DateTimeOffset GetUtcNow() => utcNow;
        public override long GetTimestamp() => timestamp;

        public void Advance(TimeSpan duration)
        {
            utcNow += duration;
            timestamp += duration.Ticks;
        }
    }

    private sealed class TinyWaveRecorder : IAudioRecorder
    {
        private TaskCompletionSource? stopEntered;
        private TaskCompletionSource? stopRelease;
        private AudioSource source;
        private string? outputPath;
        private AudioCaptureOptions? options;

        public bool IsRecording { get; private set; }
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }
        public Exception? StartException { get; set; }
        public bool DeleteArtifactsOnStartFailure { get; set; }
        public Exception? StopException { get; set; }
        public Task StopEntered => stopEntered?.Task ?? Task.CompletedTask;

        public event Action<float>? LevelUpdated;
        public event Action<AudioSignalChannel, float>? SourceLevelUpdated;
        public event Action<AudioCaptureFault>? CaptureFaulted
        {
            add { }
            remove { }
        }
        public event Action? SegmentLimitReached;

        public void TriggerSegmentLimitReached() => SegmentLimitReached?.Invoke();

        public Task StartAsync(
            AudioSource source,
            string outputPath,
            AudioCaptureOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsRecording)
            {
                throw new InvalidOperationException("The fake recorder is already running.");
            }

            this.source = source;
            this.outputPath = outputPath;
            this.options = options;
            StartCount += 1;
            IsRecording = true;
            if (source == AudioSource.MicAndSystem)
            {
                WriteTinyWave(options?.MicrophoneTrackPath
                    ?? throw new InvalidOperationException("A microphone recovery path was not supplied."), 330);
                WriteTinyWave(options.SystemTrackPath
                    ?? throw new InvalidOperationException("A system recovery path was not supplied."), 550);
            }
            else
            {
                WriteTinyWave(outputPath, 440);
            }

            if (StartException is { } startException)
            {
                if (DeleteArtifactsOnStartFailure)
                {
                    DeleteIfExists(outputPath);
                    DeleteIfExists(options?.MicrophoneTrackPath);
                    DeleteIfExists(options?.SystemTrackPath);
                }

                IsRecording = false;
                throw startException;
            }

            LevelUpdated?.Invoke(0.1f);
            SourceLevelUpdated?.Invoke(AudioSignalChannel.Microphone, 0.1f);
            return Task.CompletedTask;
        }

        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            _ = cancellationToken;
            if (!IsRecording)
            {
                return;
            }

            StopCount += 1;
            stopEntered?.TrySetResult();
            if (stopRelease is not null)
            {
                await stopRelease.Task.ConfigureAwait(false);
            }

            IsRecording = false;
            var stopException = StopException;
            if (stopException is not null)
            {
                throw stopException;
            }

            if (source == AudioSource.MicAndSystem)
            {
                WaveAudioTools.MixToWave(
                    [options!.MicrophoneTrackPath!, options.SystemTrackPath!],
                    outputPath!);
            }

            LevelUpdated?.Invoke(0);
            SourceLevelUpdated?.Invoke(AudioSignalChannel.Microphone, 0);
            SourceLevelUpdated?.Invoke(AudioSignalChannel.System, 0);
        }

        public void BlockNextStop()
        {
            stopEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            stopRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void ReleaseBlockedStop()
        {
            stopRelease?.TrySetResult();
        }

        private static void WriteTinyWave(string path, double frequency)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
            var format = new WaveFormat(8000, 16, 1);
            using var writer = new WaveFileWriter(path, format);
            var buffer = new byte[format.AverageBytesPerSecond / 50];
            for (var sample = 0; sample < buffer.Length / 2; sample++)
            {
                var value = (short)(Math.Sin(2 * Math.PI * frequency * sample / format.SampleRate) * 2000);
                buffer[sample * 2] = (byte)(value & 0xff);
                buffer[sample * 2 + 1] = (byte)((value >> 8) & 0xff);
            }

            writer.Write(buffer, 0, buffer.Length);
        }

        private static void DeleteIfExists(string? path)
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }
}
