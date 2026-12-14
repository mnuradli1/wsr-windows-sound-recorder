using System.IO;
using WSR.Core.Models;
using WSR.Windows.Services;
using WSR.Windows.ViewModels;

namespace WSR.Windows.Tests;

[Collection("Localization")]
public sealed class PlaybackViewModelTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        $"wsr-playback-view-model-tests-{Guid.NewGuid():N}");

    [Fact]
    public async Task LoadRecording_UsesInjectedWaveformReaderAndCachesSameSelection()
    {
        var recording = CreateRecording("Selection", durationSeconds: 42.5);
        var requestedPaths = new List<string>();
        using var viewModel = new PlaybackViewModel(
            waveformReader: path =>
            {
                requestedPaths.Add(path);
                return [0.1, 0.4, 0.9];
            },
            playbackEngine: new FakeAudioPlaybackEngine());

        viewModel.LoadRecording(recording);
        await viewModel.WhenWaveformLoadedAsync();

        Assert.Same(recording, viewModel.SelectedRecording);
        Assert.Equal(recording.AudioPath, Assert.Single(requestedPaths));
        Assert.Equal([0.1, 0.4, 0.9], viewModel.WaveformPeaks);
        Assert.Equal(42.5, viewModel.SelectedRecordingDurationSeconds);
        Assert.Equal(new AudioTrimRange(0, 42.5), viewModel.CurrentTrimRange);
        Assert.True(viewModel.HasSelectedRecording);
        Assert.True(viewModel.CanPlaySelected);
        Assert.True(viewModel.CanSeek);

        recording.Metadata.DurationSeconds = 18;
        viewModel.LoadRecording(recording);
        await viewModel.WhenWaveformLoadedAsync();

        Assert.Single(requestedPaths);
        Assert.Equal(18, viewModel.TrimEndSeconds);
        Assert.Equal(0, viewModel.PlaybackPositionSeconds);

        viewModel.LoadRecording(null);

        Assert.Empty(viewModel.WaveformPeaks);
        Assert.False(viewModel.HasSelectedRecording);
        Assert.False(viewModel.CanPlaySelected);
    }

    [Fact]
    public async Task LoadRecording_ReturnsBeforeAnalysisAndLatestSelectionWins()
    {
        var first = CreateRecording("First", durationSeconds: 60);
        var second = CreateRecording("Second", durationSeconds: 30);
        using var firstStarted = new ManualResetEventSlim();
        using var releaseFirst = new ManualResetEventSlim();
        using var firstFinished = new ManualResetEventSlim();
        using var viewModel = new PlaybackViewModel(
            cancellableWaveformReader: (path, cancellationToken) =>
            {
                if (path == first.AudioPath)
                {
                    firstStarted.Set();
                    releaseFirst.Wait(TimeSpan.FromSeconds(2));
                    firstFinished.Set();
                }

                cancellationToken.ThrowIfCancellationRequested();
                return path == first.AudioPath ? [0.1] : [0.8];
            },
            playbackEngine: new FakeAudioPlaybackEngine());
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        viewModel.LoadRecording(first);
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromMilliseconds(500));
        Assert.True(firstStarted.Wait(TimeSpan.FromSeconds(1)));
        Assert.True(viewModel.IsWaveformLoading);

        viewModel.LoadRecording(second);
        await viewModel.WhenWaveformLoadedAsync().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Same(second, viewModel.SelectedRecording);
        Assert.Equal([0.8], viewModel.WaveformPeaks);
        Assert.False(viewModel.IsWaveformLoading);

        releaseFirst.Set();
        Assert.True(firstFinished.Wait(TimeSpan.FromSeconds(1)));
        await Task.Delay(25);

        Assert.Same(second, viewModel.SelectedRecording);
        Assert.Equal([0.8], viewModel.WaveformPeaks);
    }

    [Fact]
    public void TrimRange_ResetAndSaveCopy_StayNormalizedAndRaiseStatusNotifications()
    {
        var recording = CreateRecording("Trim source", durationSeconds: 60);
        var writes = new List<TrimWrite>();
        var notifications = new List<PlaybackNotificationEventArgs>();
        using var viewModel = new PlaybackViewModel(
            waveformReader: _ => [],
            trimWriter: (source, destination, start, end) =>
                writes.Add(new TrimWrite(source, destination, start, end)),
            playbackEngine: new FakeAudioPlaybackEngine());
        viewModel.NotificationRaised += (_, _) => throw new InvalidOperationException("observer failure");
        viewModel.NotificationRaised += (_, args) => notifications.Add(args);
        viewModel.LoadRecording(recording);

        viewModel.TrimStartSeconds = 15;
        viewModel.TrimEndSeconds = 100;
        Assert.Equal(new AudioTrimRange(15, 60), viewModel.CurrentTrimRange);
        Assert.True(viewModel.HasActiveTrim);

        viewModel.TrimEndSeconds = 10;
        Assert.Equal(new AudioTrimRange(15, 15), viewModel.CurrentTrimRange);
        Assert.False(viewModel.CanSaveTrimmedCopy);

        Assert.True(viewModel.ResetTrimCommand.CanExecute(null));
        viewModel.ResetTrimCommand.Execute(null);
        Assert.Equal(new AudioTrimRange(0, 60), viewModel.CurrentTrimRange);
        Assert.False(viewModel.HasActiveTrim);
        Assert.Contains(notifications, item => item.Kind == PlaybackNotificationKind.Status);

        viewModel.TrimStartSeconds = 5;
        viewModel.TrimEndSeconds = 20;
        var requestedOutput = Path.Combine(root, "exports", "trimmed.wav");

        var succeeded = viewModel.TrySaveTrimmedCopy(requestedOutput, out var savedPath);

        Assert.True(succeeded);
        Assert.Equal(Path.GetFullPath(requestedOutput), savedPath);
        var write = Assert.Single(writes);
        Assert.Equal(recording.AudioPath, write.Source);
        Assert.Equal(Path.GetFullPath(requestedOutput), write.Destination);
        Assert.Equal(5, write.StartSeconds);
        Assert.Equal(20, write.EndSeconds);
        var savedNotification = Assert.Single(notifications, item => item.OutputPath is not null);
        Assert.Equal(PlaybackNotificationKind.Status, savedNotification.Kind);
        Assert.Equal(savedPath, savedNotification.OutputPath);
    }

    [Fact]
    public async Task SaveTrimmedCopyToPathAsync_RunsOffCallerThreadAndRaisesStatusNotification()
    {
        var recording = CreateRecording("Async trim", durationSeconds: 60);
        var callerThreadId = Environment.CurrentManagedThreadId;
        var writerThreadId = -1;
        var notifications = new List<PlaybackNotificationEventArgs>();
        using var viewModel = new PlaybackViewModel(
            waveformReader: _ => [],
            trimWriter: (_, _, _, _) => writerThreadId = Environment.CurrentManagedThreadId,
            dispatch: action => action(),
            playbackEngine: new FakeAudioPlaybackEngine());
        viewModel.NotificationRaised += (_, args) => notifications.Add(args);
        viewModel.LoadRecording(recording);
        viewModel.TrimStartSeconds = 5;
        viewModel.TrimEndSeconds = 20;

        var destination = Path.Combine(root, "exports", "async-trimmed.wav");
        var saved = await viewModel.SaveTrimmedCopyToPathAsync(destination);

        Assert.Equal(Path.GetFullPath(destination), saved);
        Assert.NotEqual(-1, writerThreadId);
        Assert.True(viewModel.CanSaveTrimmedCopy);
        Assert.Contains(notifications, n => n.Kind == PlaybackNotificationKind.Status && n.OutputPath == saved);
    }

    [Fact]
    public void TrySaveTrimmedCopy_ReportsValidationAndWriterFailuresWithoutThrowing()
    {
        var recording = CreateRecording("Failure source", durationSeconds: 30);
        var notifications = new List<PlaybackNotificationEventArgs>();
        using var viewModel = new PlaybackViewModel(
            waveformReader: _ => [],
            trimWriter: (_, _, _, _) => throw new IOException("synthetic writer failure"),
            playbackEngine: new FakeAudioPlaybackEngine());
        viewModel.NotificationRaised += (_, args) => notifications.Add(args);

        Assert.False(viewModel.TrySaveTrimmedCopy(null, out var noSelectionPath));
        Assert.Null(noSelectionPath);
        Assert.Equal(PlaybackNotificationKind.Error, Assert.Single(notifications).Kind);

        notifications.Clear();
        viewModel.LoadRecording(recording);
        viewModel.TrimStartSeconds = 3;
        viewModel.TrimEndSeconds = 8;

        Assert.False(viewModel.TrySaveTrimmedCopy(null, out var failedPath));
        Assert.Null(failedPath);
        var failure = Assert.Single(notifications);
        Assert.Equal(PlaybackNotificationKind.Error, failure.Kind);
        Assert.Contains("synthetic writer failure", failure.Message);
    }

    [Fact]
    public void PreviewTrimRangeCommand_UsesTrimStartUnlessPositionIsInsideRange()
    {
        var recording = CreateRecording("Preview source", durationSeconds: 60);
        using var viewModel = new PlaybackViewModel(
            waveformReader: _ => [],
            playbackEngine: new FakeAudioPlaybackEngine());
        viewModel.LoadRecording(recording);

        Assert.False(viewModel.PreviewTrimRangeCommand.CanExecute(null));

        viewModel.TrimStartSeconds = 10;
        viewModel.TrimEndSeconds = 20;
        Assert.True(viewModel.CanPreviewTrimRange);
        Assert.True(viewModel.PreviewTrimRangeCommand.CanExecute(null));

        viewModel.Seek(30);
        viewModel.PreviewTrimRangeCommand.Execute(null);
        Assert.Equal(10, viewModel.PlaybackPositionSeconds);
        Assert.True(viewModel.IsPlaying);

        viewModel.PausePlayback();
        viewModel.Seek(15);
        viewModel.PreviewTrimRangeCommand.Execute(null);
        Assert.Equal(15, viewModel.PlaybackPositionSeconds);
        Assert.True(viewModel.IsPlaying);
    }

    [Fact]
    public void PreviewTrimRangeCommand_StopsAtTrimEndWithoutChangingNormalPlaybackBoundary()
    {
        var recording = CreateRecording("Preview boundary", durationSeconds: 60);
        var engine = new FakeAudioPlaybackEngine();
        using var viewModel = new PlaybackViewModel(
            waveformReader: _ => [],
            playbackEngine: engine);
        var notifications = new List<PlaybackNotificationEventArgs>();
        viewModel.NotificationRaised += (_, args) => notifications.Add(args);
        viewModel.LoadRecording(recording);
        viewModel.TrimStartSeconds = 10;
        viewModel.TrimEndSeconds = 20;

        viewModel.PreviewTrimRangeCommand.Execute(null);
        engine.Position = TimeSpan.FromSeconds(20.4);
        viewModel.SyncPlaybackPosition();

        Assert.False(viewModel.IsPlaying);
        Assert.Equal(20, viewModel.PlaybackPositionSeconds);
        Assert.Contains(
            notifications,
            item => item.Message == LocalizationService.Current.Get("TrimPreviewStarted"));
        Assert.Contains(
            notifications,
            item => item.Message == LocalizationService.Current.Get("TrimPreviewFinished"));

        viewModel.TogglePlaybackCommand.Execute(null);
        engine.Position = TimeSpan.FromSeconds(21);
        viewModel.SyncPlaybackPosition();

        Assert.True(viewModel.IsPlaying);
        Assert.Equal(21, viewModel.PlaybackPositionSeconds);
    }

    [Fact]
    public void RefreshLocalization_RaisesEveryLocalizedProjection()
    {
        using var viewModel = new PlaybackViewModel(
            waveformReader: _ => [],
            playbackEngine: new FakeAudioPlaybackEngine());
        var changed = new HashSet<string>(StringComparer.Ordinal);
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is not null)
            {
                changed.Add(args.PropertyName);
            }
        };

        viewModel.RefreshLocalization();

        Assert.Contains(nameof(PlaybackViewModel.PlayButtonText), changed);
        Assert.Contains(nameof(PlaybackViewModel.PlaybackPositionText), changed);
        Assert.Contains(nameof(PlaybackViewModel.TrimRangeValueText), changed);
        Assert.Contains(nameof(PlaybackViewModel.TrimRangeText), changed);
        Assert.Contains(nameof(PlaybackViewModel.SelectedRecordingTitle), changed);
        Assert.Contains(nameof(PlaybackViewModel.SelectedRecordingPath), changed);
        Assert.Contains(nameof(PlaybackViewModel.SelectedRecordingMeta), changed);
        Assert.Equal(
            LocalizationService.Current.Get("NoRecordingSelected"),
            viewModel.SelectedRecordingTitle);
    }

    [Fact]
    public void Dispose_IsIdempotentAndRejectsFurtherStatefulOperations()
    {
        var viewModel = new PlaybackViewModel(
            waveformReader: _ => [],
            playbackEngine: new FakeAudioPlaybackEngine());

        viewModel.Dispose();
        viewModel.Dispose();
        viewModel.StopPlayback();

        Assert.Throws<ObjectDisposedException>(() => viewModel.LoadRecording(null));
        Assert.Throws<ObjectDisposedException>(() => viewModel.Seek(1));
        Assert.Throws<ObjectDisposedException>(() => viewModel.TrySaveTrimmedCopy(null, out _));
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

    private RecordingItem CreateRecording(string displayName, double durationSeconds)
    {
        Directory.CreateDirectory(root);
        var audioFileName = $"{Guid.NewGuid():N}.wav";
        File.WriteAllBytes(Path.Combine(root, audioFileName), [0, 1, 2, 3]);
        var startedAt = new DateTimeOffset(2026, 7, 15, 9, 0, 0, TimeSpan.Zero);
        return new RecordingItem(
            new RecordingMetadata
            {
                Id = Guid.NewGuid(),
                DisplayName = displayName,
                Source = AudioSource.Microphone,
                AudioFileName = audioFileName,
                StartedAt = startedAt,
                EndedAt = startedAt.AddSeconds(durationSeconds),
                DurationSeconds = durationSeconds,
                CreatedAt = startedAt,
                UpdatedAt = startedAt
            },
            root);
    }

    private sealed record TrimWrite(
        string Source,
        string Destination,
        double StartSeconds,
        double EndSeconds);

    private sealed class FakeAudioPlaybackEngine : IAudioPlaybackEngine
    {
        public TimeSpan Position { get; set; }
        public double SpeedRatio { get; set; } = 1;
        public string? OpenedPath { get; private set; }
        public bool IsPlaying { get; private set; }

        public event EventHandler? MediaOpened;
        public event EventHandler? MediaEnded { add { } remove { } }
        public event EventHandler<string>? MediaFailed { add { } remove { } }

        public void Open(string audioPath)
        {
            OpenedPath = audioPath;
            MediaOpened?.Invoke(this, EventArgs.Empty);
        }

        public void Play() => IsPlaying = true;
        public void Pause() => IsPlaying = false;

        public void Stop()
        {
            IsPlaying = false;
            Position = TimeSpan.Zero;
        }

        public void Close()
        {
            IsPlaying = false;
            OpenedPath = null;
        }

        public void Dispose()
        {
            Close();
        }
    }
}
