using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.AI;
using WSR.Services.Audio;
using WSR.Windows.Services;
using WSR.Windows.ViewModels;

namespace WSR.Windows.Tests;

#pragma warning disable xUnit1031 // Preserve WPF MediaPlayer thread affinity in tests without a WPF test dispatcher.
public sealed class MainViewModelTranscriptTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        $"wsr-main-transcript-tests-{Guid.NewGuid():N}");

    [Fact]
    public void SelectionChange_FlushesPendingTranscriptEditBeforeLoadingNextRecording()
    {
        var (first, second) = CreateRecordings();
        using var viewModel = CreateViewModel();
        viewModel.InitializeAsync().GetAwaiter().GetResult();

        viewModel.SelectedRecording = Find(viewModel, first.Id);
        WaitUntil(() => viewModel.TranscriptText == "first original");
        var savedStateText = viewModel.TranscriptSaveStatusText;

        viewModel.TranscriptText = "first edited but still inside debounce window";
        Assert.True(viewModel.IsTranscriptDirty);
        Assert.NotEqual(savedStateText, viewModel.TranscriptSaveStatusText);

        viewModel.SelectedRecording = Find(viewModel, second.Id);

        Assert.Equal(
            "first edited but still inside debounce window",
            File.ReadAllText(first.TranscriptPath));
        WaitUntil(() => viewModel.TranscriptText == "second original");
        Assert.False(viewModel.IsTranscriptDirty);
        Assert.False(viewModel.IsTranscriptSaving);
    }

    [Fact]
    public void Shutdown_FlushesPendingTranscriptEditBeforeDisposal()
    {
        var (first, _) = CreateRecordings();
        var viewModel = CreateViewModel();
        viewModel.InitializeAsync().GetAwaiter().GetResult();
        viewModel.SelectedRecording = Find(viewModel, first.Id);
        WaitUntil(() => viewModel.TranscriptText == "first original");

        viewModel.TranscriptText = "saved by shutdown flush";
        Assert.True(viewModel.IsTranscriptDirty);

        viewModel.ShutdownAsync().GetAwaiter().GetResult();

        Assert.Equal("saved by shutdown flush", File.ReadAllText(first.TranscriptPath));
        Assert.False(viewModel.IsTranscriptDirty);
    }

    [Fact]
    public void Constructor_DoesNotCreateOrEnumerateConfiguredRecordingFolder()
    {
        var folder = Path.Combine(root, "deferred-library");
        var viewModel = CreateViewModel(folder);

        Assert.False(Directory.Exists(folder));
        Assert.False(viewModel.IsLibraryAvailable);
        Assert.False(viewModel.HasLibraryUnavailableError);
        viewModel.Dispose();
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void InitializeAsync_UnusableRecordingFolderKeepsViewModelAliveForRetryOrFolderChange()
    {
        Directory.CreateDirectory(root);
        var folderThatIsAFile = Path.Combine(root, "not-a-folder");
        File.WriteAllText(folderThatIsAFile, "occupied");
        using var viewModel = CreateViewModel(folderThatIsAFile);

        viewModel.InitializeAsync().GetAwaiter().GetResult();

        Assert.False(viewModel.IsLibraryAvailable);
        Assert.True(viewModel.HasLibraryUnavailableError);
        Assert.True(viewModel.CanRetryLibrary);
        Assert.True(viewModel.CanChangeLibraryFolder);
        Assert.Contains(folderThatIsAFile, viewModel.LibraryUnavailableMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ShutdownAsync_FinalizesActiveRecordingBeforeCancellingViewModelLifetime()
    {
        var folder = Path.Combine(root, "shutdown-recording-library");
        var recorder = new FakeAudioRecorder();
        var viewModel = CreateViewModel(folder, recorder);
        AwaitWithDispatcher(viewModel.InitializeAsync);
        AwaitWithDispatcher(viewModel.ToggleRecordingFromShellAsync);
        Assert.True(viewModel.IsRecording);

        AwaitWithDispatcher(viewModel.ShutdownAsync);

        var saved = Assert.Single(new RecordingLibrary(folder).LoadRecordings());
        Assert.True(File.Exists(saved.AudioPath));
        Assert.False(recorder.StopObservedCancelledToken);
    }

    [Fact]
    public void ExportDestination_UsesDisplayNameWithoutExposingInternalAudioFileName()
    {
        var (first, _) = CreateRecordings();
        using var viewModel = CreateViewModel();
        viewModel.InitializeAsync().GetAwaiter().GetResult();
        viewModel.SelectedRecording = Find(viewModel, first.Id);

        Assert.Contains(first.DisplayName, viewModel.ExportDestinationText, StringComparison.Ordinal);
        Assert.DoesNotContain(
            Path.GetFileName(first.AudioPath),
            viewModel.ExportDestinationText,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TranscriptKeystroke_NotifiesOnlyTranscriptExportAndSaveDependencies()
    {
        var (first, _) = CreateRecordings();
        using var viewModel = CreateViewModel();
        viewModel.InitializeAsync().GetAwaiter().GetResult();
        viewModel.SelectedRecording = Find(viewModel, first.Id);
        WaitUntil(() => !viewModel.IsTranscriptLoading && viewModel.TranscriptText == "first original");

        var notifications = new List<string>();
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is { } propertyName)
            {
                notifications.Add(propertyName);
            }
        };

        viewModel.TranscriptText = "one edited keystroke";

        var notified = notifications.ToHashSet(StringComparer.Ordinal);
        var requiredNotifications = new[]
        {
            nameof(MainViewModel.TranscriptText),
            nameof(MainViewModel.HasTranscriptText),
            nameof(MainViewModel.CanSummarize),
            nameof(MainViewModel.CanCopyTranscript),
            nameof(MainViewModel.CanCopyTranscriptAndSummary),
            nameof(MainViewModel.CanExportTranscript),
            nameof(MainViewModel.ExportPreviewText),
            nameof(MainViewModel.HasExportPreview),
            nameof(MainViewModel.IsTranscriptDirty),
            nameof(MainViewModel.TranscriptSaveStatusText),
            nameof(MainViewModel.CanSaveTranscript)
        };
        Assert.True(
            requiredNotifications.All(notified.Contains),
            $"Missing notifications: {string.Join(", ", requiredNotifications.Except(notified))}");

        Assert.DoesNotContain(nameof(MainViewModel.FolderPath), notifications);
        Assert.DoesNotContain(nameof(MainViewModel.FolderReadinessText), notifications);
        Assert.DoesNotContain(nameof(MainViewModel.DeviceStatusText), notifications);
        Assert.DoesNotContain(nameof(MainViewModel.RecordingButtonText), notifications);
        Assert.DoesNotContain(nameof(MainViewModel.PauseButtonText), notifications);
        Assert.DoesNotContain(nameof(MainViewModel.SelectedRecordingTitle), notifications);
        Assert.DoesNotContain(nameof(MainViewModel.SelectedRecordingPath), notifications);
        Assert.DoesNotContain(nameof(MainViewModel.SelectedRecordingMeta), notifications);
        Assert.DoesNotContain(nameof(MainViewModel.RecordingCountText), notifications);
        Assert.DoesNotContain(nameof(MainViewModel.HasRecordings), notifications);
        Assert.DoesNotContain(nameof(MainViewModel.HasSummaryText), notifications);
        Assert.DoesNotContain(nameof(MainViewModel.CanCopySummary), notifications);
        Assert.True(
            notifications.Count < 20,
            $"A transcript keystroke raised {notifications.Count} notifications: {string.Join(", ", notifications)}");
    }

    [Fact]
    public void ExportPreviewCache_IsInvalidatedByTextFormatAndSegmentChanges()
    {
        var (first, _) = CreateRecordings();
        using var viewModel = CreateViewModel();
        viewModel.InitializeAsync().GetAwaiter().GetResult();
        viewModel.SelectedRecording = Find(viewModel, first.Id);
        WaitUntil(() => !viewModel.IsTranscriptLoading && viewModel.TranscriptText == "first original");

        Assert.Contains("first original", viewModel.ExportPreviewText, StringComparison.Ordinal);
        Assert.Equal(viewModel.ExportPreviewText, viewModel.ExportPreviewText);

        viewModel.TranscriptText = "preview must use the current draft";
        Assert.Contains("preview must use the current draft", viewModel.ExportPreviewText, StringComparison.Ordinal);
        Assert.DoesNotContain("first original", viewModel.ExportPreviewText, StringComparison.Ordinal);

        viewModel.SelectedExportFormat = TranscriptExportFormat.Srt;
        Assert.False(viewModel.HasExportPreview);
        viewModel.TranscriptSegments.Add(new TranscriptSegment
        {
            StartTime = 1,
            EndTime = 2,
            Text = "segment added after the preview was cached"
        });

        Assert.True(viewModel.HasExportPreview);
        Assert.Contains("segment added after the preview was cached", viewModel.ExportPreviewText, StringComparison.Ordinal);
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

    private MainViewModel CreateViewModel(
        string? recordingsFolder = null,
        FakeAudioRecorder? recorder = null)
    {
        var settingsStore = new AppSettingsStore(Path.Combine(root, "settings.json"));
        settingsStore.Save(new AppSettings
        {
            RecordingsFolderPath = recordingsFolder ?? Path.Combine(root, "library"),
            SelectedSource = AudioSource.Microphone
        });

        return new MainViewModel(
            recorder ?? new FakeAudioRecorder(),
            new FakeAIService(),
            new FakeAudioDeviceCatalog(),
            settingsStore,
            new FakeCredentialStore());
    }

    private (RecordingItem First, RecordingItem Second) CreateRecordings()
    {
        Directory.CreateDirectory(root);
        var sourceFolder = Path.Combine(root, "sources");
        Directory.CreateDirectory(sourceFolder);
        var firstSource = Path.Combine(sourceFolder, "first.wav");
        var secondSource = Path.Combine(sourceFolder, "second.wav");
        WriteSilentWave(firstSource);
        WriteSilentWave(secondSource);

        var library = new RecordingLibrary(Path.Combine(root, "library"));
        var first = library.ImportAudio(firstSource, "First", durationSeconds: 0.1);
        var second = library.ImportAudio(secondSource, "Second", durationSeconds: 0.1);
        library.WriteTranscript("first original", first);
        library.WriteTranscript("second original", second);
        return (first, second);
    }

    private static RecordingItem Find(MainViewModel viewModel, Guid id) =>
        viewModel.Library.AllRecordings.Single(recording => recording.Id == id);

    private static void WaitUntil(Func<bool> condition)
    {
        var timeout = Stopwatch.StartNew();
        while (!condition())
        {
            if (timeout.Elapsed > TimeSpan.FromSeconds(5))
            {
                throw new TimeoutException("The selected transcript was not loaded in time.");
            }

            Thread.Sleep(20);
        }
    }

    private static void AwaitWithDispatcher(Func<Task> action)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(
            new DispatcherSynchronizationContext(dispatcher));
        try
        {
            var task = action();
            if (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                _ = task.ContinueWith(
                    _ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                Dispatcher.PushFrame(frame);
            }

            task.GetAwaiter().GetResult();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }
    }

    private static void WriteSilentWave(string path)
    {
        const short channels = 1;
        const int sampleRate = 8000;
        const short bitsPerSample = 16;
        const int sampleCount = 800;
        var dataLength = sampleCount * channels * (bitsPerSample / 8);

        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8.ToArray());
        writer.Write(36 + dataLength);
        writer.Write("WAVE"u8.ToArray());
        writer.Write("fmt "u8.ToArray());
        writer.Write(16);
        writer.Write((short)1);
        writer.Write(channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * channels * (bitsPerSample / 8));
        writer.Write((short)(channels * (bitsPerSample / 8)));
        writer.Write(bitsPerSample);
        writer.Write("data"u8.ToArray());
        writer.Write(dataLength);
        writer.Write(new byte[dataLength]);
    }

    private sealed class FakeCredentialStore : IApiCredentialStore
    {
        public string? ReadApiKey(AIProvider provider) => null;
        public void WriteApiKey(AIProvider provider, string apiKey) { }
        public void DeleteApiKey(AIProvider provider) { }
    }

    private sealed class FakeAudioDeviceCatalog : IAudioDeviceCatalog
    {
        public IReadOnlyList<AudioCaptureDevice> GetMicrophones() =>
            [new AudioCaptureDevice { Id = "", Name = "Default microphone", Channel = AudioSignalChannel.Microphone }];

        public IReadOnlyList<AudioCaptureDevice> GetSystemOutputs() =>
            [new AudioCaptureDevice { Id = "", Name = "Default output", Channel = AudioSignalChannel.System }];

        public AudioDeviceReadiness GetMicrophoneReadiness(string? microphoneDeviceId) =>
            AudioDeviceReadiness.Ready;
    }

    private sealed class FakeAudioRecorder : IAudioRecorder
    {
        public bool IsRecording { get; private set; }
        public bool StopObservedCancelledToken { get; private set; }
        public event Action<float>? LevelUpdated { add { } remove { } }
        public event Action<AudioSignalChannel, float>? SourceLevelUpdated { add { } remove { } }
        public event Action<AudioCaptureFault>? CaptureFaulted { add { } remove { } }

        public Task StartAsync(
            AudioSource source,
            string outputPath,
            AudioCaptureOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            WriteSilentWave(outputPath);
            IsRecording = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            StopObservedCancelledToken = cancellationToken.IsCancellationRequested;
            IsRecording = false;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeAIService : IAIService
    {
        public Task<TranscribeResponse> TranscribeAsync(
            string audioPath,
            AIProvider provider,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<SummarizeResponse> SummarizeAsync(
            string transcript,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<string> GenerateTitleAsync(
            string transcript,
            AIProvider provider,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
#pragma warning restore xUnit1031
