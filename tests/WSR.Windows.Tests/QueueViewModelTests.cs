using System.IO;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.AI;
using WSR.Windows.ViewModels;

namespace WSR.Windows.Tests;

public sealed class QueueViewModelTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        $"wsr-queue-view-model-tests-{Guid.NewGuid():N}");

    [Fact]
    public async Task Constructor_ProjectsDurableJobsAndDerivedFlags()
    {
        var context = CreateContext();
        var recording = context.AddRecording("Planning");
        var service = context.CreateService();
        var queued = service.Enqueue(recording, AIProvider.OpenAI);

        await using var viewModel = new QueueViewModel(service, action => action());

        Assert.Equal(queued.Job.Id, Assert.Single(viewModel.TranscriptionJobs).Id);
        Assert.Equal(queued.Job.Id, viewModel.SelectedJob?.Id);
        Assert.True(viewModel.HasQueueJobs);
        Assert.True(viewModel.HasPendingJobs);
        Assert.True(viewModel.HasCancelableJob);
        Assert.True(viewModel.ShowQueueBanner);
        Assert.False(viewModel.HasFailedJobs);
        Assert.Equal("Queued: Planning", viewModel.QueueStatusText);
        Assert.True(viewModel.HasPendingJobForRecording(recording.Id));
    }

    [Fact]
    public async Task StateChanged_IsAppliedOnlyThroughSuppliedDispatcher()
    {
        var context = CreateContext();
        var recording = context.AddRecording("Dispatched");
        var pendingDispatches = new Queue<Action>();
        var service = context.CreateService();
        await using var viewModel = new QueueViewModel(
            service,
            action => pendingDispatches.Enqueue(action));
        var stateApplied = false;
        viewModel.StateApplied += (_, _) =>
        {
            Assert.Single(viewModel.TranscriptionJobs);
            stateApplied = true;
        };

        service.Enqueue(recording, AIProvider.OpenAI);

        Assert.Empty(viewModel.TranscriptionJobs);
        Assert.False(stateApplied);
        Assert.Single(pendingDispatches).Invoke();
        Assert.Single(viewModel.TranscriptionJobs);
        Assert.True(stateApplied);
    }

    [Fact]
    public async Task CancelAndRetry_UpdatePresentationAndKeepIndependentJobIds()
    {
        var context = CreateContext();
        var recording = context.AddRecording("Retry me");
        var service = context.CreateService();
        await using var viewModel = new QueueViewModel(service, action => action());
        var original = viewModel.Enqueue(recording, AIProvider.OpenAI).Job;

        Assert.True(viewModel.Cancel());
        Assert.False(viewModel.HasPendingJobs);
        Assert.True(viewModel.HasRetryableJob);
        Assert.Equal(TranscriptionJobStatus.Cancelled, viewModel.SelectedJob?.Status);

        var retry = viewModel.Retry(viewModel.SelectedJob);

        Assert.True(retry.Enqueued);
        Assert.NotEqual(original.Id, retry.Job.Id);
        Assert.Equal(2, viewModel.AllJobs.Count);
        Assert.True(viewModel.HasPendingJobs);
        Assert.True(viewModel.HasPendingJobForRecording(recording.Id));
        Assert.Equal(retry.Job.Id, viewModel.SelectedJob?.Id);
    }

    [Fact]
    public async Task FullJobSnapshot_IsNotTruncatedAndExplicitSelectionTargetsOlderJob()
    {
        var context = CreateContext();
        var service = context.CreateService();
        var queued = Enumerable.Range(1, 5)
            .Select(index => service.Enqueue(
                context.AddRecording($"Queue item {index}"),
                AIProvider.OpenAI).Job)
            .ToList();
        await using var viewModel = new QueueViewModel(
            service,
            action => action(),
            visibleJobLimit: 3);

        Assert.Equal(3, viewModel.TranscriptionJobs.Count);
        Assert.Equal(5, viewModel.AllJobs.Count);

        var oldest = queued[0];
        Assert.DoesNotContain(viewModel.TranscriptionJobs, job => job.Id == oldest.Id);
        viewModel.SelectedJob = oldest;
        viewModel.IsQueueDetailsOpen = true;

        Assert.True(viewModel.Cancel(viewModel.SelectedJob));
        Assert.Equal(
            TranscriptionJobStatus.Cancelled,
            viewModel.AllJobs.Single(job => job.Id == oldest.Id).Status);
        Assert.Equal(oldest.Id, viewModel.SelectedJob?.Id);
        Assert.True(viewModel.IsQueueDetailsOpen);
    }

    [Fact]
    public async Task TranscribingStatus_UsesStructuredFallbackFlagInsteadOfEnglishMessageParsing()
    {
        var context = CreateContext();
        var recording = context.AddRecording("Structured fallback");
        var service = context.CreateService(
            new SuccessfulAIService(),
            new WarningAudioPreparer(),
            _ => true);
        await using var viewModel = new QueueViewModel(service, action => action());
        string? serviceMessage = null;
        string? localizedStatus = null;
        viewModel.StateApplied += (_, state) =>
        {
            if (state.Stage == TranscriptionQueueStage.Transcribing)
            {
                serviceMessage = state.Message;
                localizedStatus = viewModel.QueueStatusText;
            }
        };

        viewModel.Enqueue(recording, AIProvider.OpenAI);
        await viewModel.ProcessAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("Transcribing Structured fallback.", serviceMessage);
        Assert.Equal(
            "Transcribing Structured fallback. Audio compression was unavailable, so WSR is uploading the prepared WAV.",
            localizedStatus);
        Assert.True(Assert.Single(viewModel.AllJobs).UsedUncompressedAudioFallback);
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
        var folder = Path.Combine(root, Guid.NewGuid().ToString("N"), "library");
        Directory.CreateDirectory(folder);
        return new TestContext(folder);
    }

    private sealed class TestContext(string folder)
    {
        private int sourceIndex;

        public RecordingLibrary Library { get; } = new(folder);
        public TranscriptionJobStore JobStore { get; } = new(folder);

        public RecordingItem AddRecording(string name)
        {
            var importFolder = Path.Combine(Path.GetDirectoryName(folder)!, "imports");
            Directory.CreateDirectory(importFolder);
            var source = Path.Combine(
                importFolder,
                $"source-{Interlocked.Increment(ref sourceIndex)}.mp3");
            File.WriteAllBytes(source, [1, 2, 3, 4]);
            return Library.ImportAudio(source, name, durationSeconds: 30);
        }

        public TranscriptionQueueService CreateService(
            IAIService? aiService = null,
            ITranscriptionAudioPreparer? audioPreparer = null,
            Func<AIProvider, bool>? providerReady = null)
        {
            return new TranscriptionQueueService(
                Library,
                JobStore,
                aiService ?? new UnusedAIService(),
                providerReady ?? (_ => false),
                audioPreparer);
        }
    }

    private sealed class UnusedAIService : IAIService
    {
        public Task<TranscribeResponse> TranscribeAsync(
            string audioPath,
            AIProvider provider,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<SummarizeResponse> SummarizeAsync(
            string transcript,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<string> GenerateTitleAsync(
            string transcript,
            AIProvider provider,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class SuccessfulAIService : IAIService
    {
        public Task<TranscribeResponse> TranscribeAsync(
            string audioPath,
            AIProvider provider,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new TranscribeResponse
            {
                Text = "Transcript",
                Provider = provider
            });

        public Task<SummarizeResponse> SummarizeAsync(
            string transcript,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<string> GenerateTitleAsync(
            string transcript,
            AIProvider provider,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class WarningAudioPreparer : ITranscriptionAudioPreparer
    {
        public Task<IPreparedTranscriptionAudio> PrepareAsync(
            RecordingItem recording,
            TranscriptionJob job,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IPreparedTranscriptionAudio>(
                new PreparedAudio(recording.AudioPath));
    }

    private sealed class PreparedAudio(string path) : IPreparedTranscriptionAudio
    {
        public string FilePath { get; } = path;
        public bool WasTrimmed => false;
        public bool WasCompressed => false;
        public string? CompressionWarning => "typed warning without localization markers";
        public void Dispose() { }
    }
}
