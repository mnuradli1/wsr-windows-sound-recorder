using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.AI;

namespace WSR.Services.Tests;

public sealed class TranscriptionQueueServiceTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        $"wsr-queue-tests-{Guid.NewGuid():N}");

    [Fact]
    public async Task ProcessAsync_SkipsUnavailableProviderAndRunsRunnableJobsInFifoOrder()
    {
        var context = CreateContext();
        var blocked = context.AddRecording("Blocked first");
        var second = context.AddRecording("Runnable second");
        var third = context.AddRecording("Runnable third");
        var ai = new FakeAIService();
        var preparer = new FakeAudioPreparer();
        await using var service = CreateService(
            context,
            ai,
            preparer,
            provider => provider == AIProvider.OpenAI);

        var blockedJob = service.Enqueue(blocked, AIProvider.ElevenLabs).Job;
        var secondJob = service.Enqueue(second, AIProvider.OpenAI).Job;
        var thirdJob = service.Enqueue(third, AIProvider.OpenAI).Job;
        SetQueueTime(context.JobStore, blockedJob.Id, DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        SetQueueTime(context.JobStore, secondJob.Id, DateTimeOffset.Parse("2026-01-01T00:00:01Z"));
        SetQueueTime(context.JobStore, thirdJob.Id, DateTimeOffset.Parse("2026-01-01T00:00:02Z"));

        await service.ProcessAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal([second.Id, third.Id], preparer.PreparedRecordingIds);
        var jobs = context.JobStore.LoadAll();
        Assert.Equal(TranscriptionJobStatus.Queued, Job(jobs, blockedJob.Id).Status);
        Assert.Equal(TranscriptionJobStatus.Completed, Job(jobs, secondJob.Id).Status);
        Assert.Equal(TranscriptionJobStatus.Completed, Job(jobs, thirdJob.Id).Status);
        Assert.Equal(2, preparer.DisposeCount);
    }

    [Fact]
    public async Task ProcessAsync_WritesSidecarsCleansPreparationAndOptionallyRenamesDefaultMeeting()
    {
        var context = CreateContext();
        var recording = context.AddRecording("Meeting 2026-07-14 09.00");
        var ai = new FakeAIService
        {
            Response = new TranscribeResponse
            {
                Text = "We assigned the Q3 launch tasks.",
                Provider = AIProvider.OpenAI,
                Segments =
                [
                    new TranscriptSegment
                    {
                        Speaker = "Speaker 1",
                        Text = "We assigned the Q3 launch tasks.",
                        StartTime = 0,
                        EndTime = 3
                    }
                ]
            },
            GeneratedTitle = "Q3 Launch Task Assignment"
        };
        var preparer = new FakeAudioPreparer();
        var stages = new ConcurrentQueue<TranscriptionQueueStage>();
        await using var service = CreateService(context, ai, preparer, _ => true);
        service.StateChanged += (_, args) => stages.Enqueue(args.Stage);

        var queued = service.Enqueue(recording, AIProvider.OpenAI);
        await service.ProcessAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var renamed = Assert.Single(context.Library.LoadRecordings());
        Assert.Equal("Q3 Launch Task Assignment", renamed.DisplayName);
        Assert.Equal("We assigned the Q3 launch tasks.", File.ReadAllText(renamed.TranscriptPath));
        var segment = Assert.Single(context.Library.LoadTranscriptSegments(renamed));
        Assert.Equal("Speaker 1", segment.Speaker);
        var completed = Job(context.JobStore.LoadAll(), queued.Job.Id);
        Assert.Equal(TranscriptionJobStatus.Completed, completed.Status);
        Assert.Equal(Path.GetFileName(renamed.TranscriptPath), completed.TranscriptFileName);
        Assert.Equal(1, ai.TitleCallCount);
        Assert.Equal(AIProvider.OpenAI, ai.LastTitleProvider);
        Assert.Equal(1, preparer.DisposeCount);
        Assert.Contains(TranscriptionQueueStage.PreparingAudio, stages);
        Assert.Contains(TranscriptionQueueStage.Transcribing, stages);
        Assert.Contains(TranscriptionQueueStage.GeneratingTitle, stages);
        Assert.Contains(TranscriptionQueueStage.Completed, stages);
    }

    [Fact]
    public async Task ProcessAsync_ElevenLabsTranscriptNeverCrossesProviderForAutomaticTitle()
    {
        var context = CreateContext();
        var recording = context.AddRecording("Meeting 2026-07-14 09.30");
        var ai = new FakeAIService
        {
            Response = new TranscribeResponse
            {
                Text = "Private ElevenLabs transcript.",
                Provider = AIProvider.ElevenLabs
            },
            GeneratedTitle = "Must Not Be Used"
        };
        await using var service = CreateService(
            context,
            ai,
            new FakeAudioPreparer(),
            _ => true);

        service.Enqueue(recording, AIProvider.ElevenLabs);
        await service.ProcessAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("Meeting 2026-07-14 09.30", Assert.Single(context.Library.LoadRecordings()).DisplayName);
        Assert.Equal(0, ai.TitleCallCount);
    }

    [Fact]
    public async Task ProcessAsync_EmptyProviderTranscriptFailsWithoutReplacingExistingSidecars()
    {
        var context = CreateContext();
        var recording = context.AddRecording("Existing transcript");
        context.Library.WriteTranscriptBundle(
            "Keep this transcript",
            [new TranscriptSegment { Speaker = "Speaker 1", Text = "Keep this segment" }],
            recording);
        var ai = new FakeAIService
        {
            Response = new TranscribeResponse
            {
                Text = "   ",
                Provider = AIProvider.OpenAI
            }
        };
        await using var service = CreateService(
            context,
            ai,
            new FakeAudioPreparer(),
            _ => true);

        var queued = service.Enqueue(recording, AIProvider.OpenAI);
        await service.ProcessAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("Keep this transcript", File.ReadAllText(recording.TranscriptPath));
        Assert.Equal("Keep this segment", Assert.Single(context.Library.LoadTranscriptSegments(recording)).Text);
        var failed = Job(context.JobStore.LoadAll(), queued.Job.Id);
        Assert.Equal(TranscriptionJobStatus.Failed, failed.Status);
        Assert.Contains("empty transcript", failed.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProcessAsync_CompressionFallbackIsSurfacedWhileWavStillCompletes()
    {
        var context = CreateContext();
        var recording = context.AddRecording("Compression fallback");
        var preparer = new FakeAudioPreparer { CompressionWarning = "Media Foundation unavailable" };
        var messages = new ConcurrentQueue<string>();
        await using var service = CreateService(
            context,
            new FakeAIService(),
            preparer,
            _ => true);
        service.StateChanged += (_, state) =>
        {
            if (state.Stage == TranscriptionQueueStage.Transcribing)
            {
                messages.Enqueue(state.Message);
            }
        };

        var queued = service.Enqueue(recording, AIProvider.OpenAI);
        await service.ProcessAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(messages, message => message == "Transcribing Compression fallback.");
        var completed = Job(context.JobStore.LoadAll(), queued.Job.Id);
        Assert.Equal(TranscriptionJobStatus.Completed, completed.Status);
        Assert.True(completed.UsedUncompressedAudioFallback);
        Assert.Equal("Media Foundation unavailable", completed.AudioPreparationWarning);
        Assert.Equal(1, preparer.DisposeCount);
    }

    [Fact]
    public async Task ProcessAsync_AutomaticTitleSettingCanDisableBestEffortRename()
    {
        var context = CreateContext();
        var recording = context.AddRecording("Meeting 2026-07-14 10.30");
        var ai = new FakeAIService { GeneratedTitle = "Should not be used" };
        await using var service = new TranscriptionQueueService(
            context.Library,
            context.JobStore,
            ai,
            _ => true,
            new FakeAudioPreparer(),
            new TranscriptionQueueOptions { GenerateAutomaticTitles = true },
            isAutomaticTitleEnabled: () => false);

        service.Enqueue(recording, AIProvider.OpenAI);
        await service.ProcessAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("Meeting 2026-07-14 10.30", Assert.Single(context.Library.LoadRecordings()).DisplayName);
        Assert.Equal(0, ai.TitleCallCount);
    }

    [Fact]
    public async Task ProcessAsync_AutomaticTitleIsLocallyCappedAtEightWords()
    {
        var context = CreateContext();
        var recording = context.AddRecording("Meeting 2026-07-14 11.00");
        var ai = new FakeAIService
        {
            GeneratedTitle = "\"Quarterly launch planning decisions and ownership across engineering marketing sales\""
        };
        await using var service = CreateService(
            context,
            ai,
            new FakeAudioPreparer(),
            _ => true);

        service.Enqueue(recording, AIProvider.OpenAI);
        await service.ProcessAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var renamed = Assert.Single(context.Library.LoadRecordings());
        Assert.Equal(
            "Quarterly launch planning decisions and ownership across engineering",
            renamed.DisplayName);
        Assert.Equal(8, renamed.DisplayName.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public async Task Enqueue_PreventsActiveDuplicateAndRetryUsesIndependentJobId()
    {
        var context = CreateContext();
        var recording = context.AddRecording("Duplicate guard");
        var ai = new FakeAIService();
        var preparer = new FakeAudioPreparer();
        await using var service = CreateService(context, ai, preparer, _ => false);

        var first = service.Enqueue(recording, AIProvider.OpenAI);
        var duplicate = service.Enqueue(recording, AIProvider.OpenAI);

        Assert.True(first.Enqueued);
        Assert.False(duplicate.Enqueued);
        Assert.Equal(first.Job.Id, duplicate.Job.Id);
        Assert.True(service.Cancel(first.Job.Id));

        var retry = service.Retry(first.Job.Id);

        Assert.True(retry.Enqueued);
        Assert.NotEqual(first.Job.Id, retry.Job.Id);
        Assert.Equal(2, retry.Job.AttemptCount);
        Assert.Equal(2, context.JobStore.LoadAll().Count);
        Assert.Equal(
            2,
            Directory.EnumerateFiles(context.Folder, ".transcription-*.json").Count());
    }

    [Fact]
    public async Task Constructor_RequeuesPersistedRunningJob()
    {
        var context = CreateContext();
        var recording = context.AddRecording("Interrupted");
        var running = TranscriptionJob.Queue(recording, AIProvider.OpenAI, false);
        running.MarkRunning();
        context.JobStore.Save(running);

        await using var service = CreateService(
            context,
            new FakeAIService(),
            new FakeAudioPreparer(),
            _ => false);

        var reconciled = Job(context.JobStore.LoadAll(), running.Id);
        Assert.Equal(TranscriptionJobStatus.Queued, reconciled.Status);
        Assert.Contains("queued again", reconciled.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, service.ReconcileInterruptedJobs());
    }

    [Fact]
    public async Task Constructor_FinalizesMatchingPublishedCheckpointWithoutUploadingAgain()
    {
        var context = CreateContext();
        var recording = context.AddRecording("Published before persistence fault");
        const string transcript = "Already published exactly once";
        var interrupted = TranscriptionJob.Queue(recording, AIProvider.OpenAI, false);
        interrupted.MarkRunning();
        interrupted.MarkPublishing(
            Path.GetFileName(recording.TranscriptPath),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(transcript))));
        context.JobStore.Save(interrupted);
        context.Library.WriteTranscriptBundle(transcript, [], recording);
        var ai = new FakeAIService();
        var preparer = new FakeAudioPreparer();

        await using var service = CreateService(context, ai, preparer, _ => true);
        await service.ProcessAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var completed = Job(context.JobStore.LoadAll(), interrupted.Id);
        Assert.Equal(TranscriptionJobStatus.Completed, completed.Status);
        Assert.Equal(transcript, File.ReadAllText(recording.TranscriptPath));
        Assert.Equal(0, ai.TranscriptionCallCount);
        Assert.Empty(preparer.PreparedRecordingIds);
    }

    [Fact]
    public async Task Constructor_RequeuesPublishedCheckpointWhenTranscriptDoesNotMatch()
    {
        var context = CreateContext();
        var recording = context.AddRecording("Incomplete publication");
        var interrupted = TranscriptionJob.Queue(recording, AIProvider.OpenAI, false);
        interrupted.MarkRunning();
        interrupted.MarkPublishing(
            Path.GetFileName(recording.TranscriptPath),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("expected"))));
        context.JobStore.Save(interrupted);
        context.Library.WriteTranscript("different", recording);

        await using var service = CreateService(
            context,
            new FakeAIService(),
            new FakeAudioPreparer(),
            _ => false);

        var requeued = Job(context.JobStore.LoadAll(), interrupted.Id);
        Assert.Equal(TranscriptionJobStatus.Queued, requeued.Status);
        Assert.Null(requeued.TranscriptContentSha256);
        Assert.Null(requeued.PublicationStartedAt);
    }

    [Fact]
    public async Task ProcessAsync_PropagatesQueueStorageFailureToCaller()
    {
        var context = CreateContext();
        var recording = context.AddRecording("Storage goes offline");
        var service = CreateService(
            context,
            new FakeAIService(),
            new FakeAudioPreparer(),
            _ => true);
        service.Enqueue(recording, AIProvider.OpenAI);
        var offlineFolder = $"{context.Folder}-offline";
        Directory.Move(context.Folder, offlineFolder);
        File.WriteAllText(context.Folder, "configured folder is temporarily unavailable");

        try
        {
            await Assert.ThrowsAnyAsync<IOException>(() => service.ProcessAsync());
        }
        finally
        {
            File.Delete(context.Folder);
            Directory.Move(offlineFolder, context.Folder);
            await Assert.ThrowsAnyAsync<IOException>(
                () => service.DisposeAsync().AsTask());
        }
    }

    [Fact]
    public async Task Cancel_CurrentJobCancelsProviderAndMarksJobCancelled()
    {
        var context = CreateContext();
        var recording = context.AddRecording("Cancel current");
        var ai = FakeAIService.Blocking();
        var preparer = new FakeAudioPreparer();
        await using var service = CreateService(context, ai, preparer, _ => true);
        var queued = service.Enqueue(recording, AIProvider.OpenAI);

        var processing = service.ProcessAsync();
        await ai.TranscriptionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(service.Cancel(queued.Job.Id));
        await processing.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(
            TranscriptionJobStatus.Cancelled,
            Job(context.JobStore.LoadAll(), queued.Job.Id).Status);
        Assert.Equal(1, preparer.DisposeCount);
    }

    [Fact]
    public async Task ReconcileInterruptedJobs_DoesNotRequeueWorkerCurrentlyOwnedByService()
    {
        var context = CreateContext();
        var recording = context.AddRecording("Still running normally");
        var ai = FakeAIService.Blocking();
        await using var service = CreateService(
            context,
            ai,
            new FakeAudioPreparer(),
            _ => true);
        var queued = service.Enqueue(recording, AIProvider.OpenAI);
        var processing = service.ProcessAsync();
        await ai.TranscriptionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, service.ReconcileInterruptedJobs());
        Assert.Equal(
            TranscriptionJobStatus.Running,
            Job(context.JobStore.LoadAll(), queued.Job.Id).Status);

        Assert.True(service.Cancel(queued.Job.Id));
        await processing.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Cancel_CurrentJobStopsDrainUntilLaterExplicitProcessCall()
    {
        var context = CreateContext();
        var firstRecording = context.AddRecording("Cancel first");
        var secondRecording = context.AddRecording("Run later");
        var ai = FakeAIService.BlockFirstThenSucceed();
        var preparer = new FakeAudioPreparer();
        await using var service = CreateService(context, ai, preparer, _ => true);
        var first = service.Enqueue(firstRecording, AIProvider.OpenAI).Job;
        var second = service.Enqueue(secondRecording, AIProvider.OpenAI).Job;
        SetQueueTime(context.JobStore, first.Id, DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        SetQueueTime(context.JobStore, second.Id, DateTimeOffset.Parse("2026-01-01T00:00:01Z"));

        var firstDrain = service.ProcessAsync();
        var concurrentCaller = service.ProcessAsync();
        await ai.TranscriptionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(service.Cancel(first.Id));
        await Task.WhenAll(firstDrain, concurrentCaller).WaitAsync(TimeSpan.FromSeconds(5));

        var afterCancellation = context.JobStore.LoadAll();
        Assert.Equal(TranscriptionJobStatus.Cancelled, Job(afterCancellation, first.Id).Status);
        Assert.Equal(TranscriptionJobStatus.Queued, Job(afterCancellation, second.Id).Status);
        Assert.Equal([firstRecording.Id], preparer.PreparedRecordingIds);

        await service.ProcessAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(
            TranscriptionJobStatus.Completed,
            Job(context.JobStore.LoadAll(), second.Id).Status);
        Assert.Equal([firstRecording.Id, secondRecording.Id], preparer.PreparedRecordingIds);
        Assert.Equal(2, preparer.DisposeCount);
    }

    [Fact]
    public async Task ShutdownAsync_RequeuesCurrentJobAndWaitsForCleanup()
    {
        var context = CreateContext();
        var recording = context.AddRecording("Shutdown current");
        var ai = FakeAIService.Blocking();
        var preparer = new FakeAudioPreparer();
        var service = CreateService(context, ai, preparer, _ => true);
        var queued = service.Enqueue(recording, AIProvider.OpenAI);
        var processing = service.ProcessAsync();
        await ai.TranscriptionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await processing.WaitAsync(TimeSpan.FromSeconds(5));

        var requeued = Job(context.JobStore.LoadAll(), queued.Job.Id);
        Assert.Equal(TranscriptionJobStatus.Queued, requeued.Status);
        Assert.Contains("queued again", requeued.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, preparer.DisposeCount);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task ShutdownAsync_TimeoutRequeuesDurablyWithoutWaitingForNonCancellablePreparation()
    {
        var context = CreateContext();
        var recording = context.AddRecording("Slow preparation");
        var preparer = new NonCancellableBlockingAudioPreparer();
        var service = CreateService(context, new FakeAIService(), preparer, _ => true);
        var queued = service.Enqueue(recording, AIProvider.OpenAI);
        var processing = service.ProcessAsync();
        await preparer.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.ShutdownAsync(timeout.Token));

        Assert.Equal(
            TranscriptionJobStatus.Queued,
            Job(context.JobStore.LoadAll(), queued.Job.Id).Status);

        preparer.Release.TrySetResult();
        await processing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(
            TranscriptionJobStatus.Queued,
            Job(context.JobStore.LoadAll(), queued.Job.Id).Status);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task StateObserverFailure_DoesNotRewriteCompletedJobAsFailed()
    {
        var context = CreateContext();
        var recording = context.AddRecording("Observer failure");
        var service = CreateService(
            context,
            new FakeAIService(),
            new FakeAudioPreparer(),
            _ => true);
        service.StateChanged += (_, _) => throw new InvalidOperationException("UI observer failed");

        var queued = service.Enqueue(recording, AIProvider.OpenAI);
        await service.ProcessAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(
            TranscriptionJobStatus.Completed,
            Job(context.JobStore.LoadAll(), queued.Job.Id).Status);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task GetSnapshot_UsesCacheWhenJobStorageCannotBeRead()
    {
        var context = CreateContext();
        var recording = context.AddRecording("Cached snapshot");
        var service = CreateService(
            context,
            new FakeAIService(),
            new FakeAudioPreparer(),
            _ => false);
        var queued = service.Enqueue(recording, AIProvider.OpenAI);
        var offlineFolder = $"{context.Folder}-offline";
        Directory.Move(context.Folder, offlineFolder);
        File.WriteAllText(context.Folder, "This file makes the configured storage path unreadable as a directory.");

        try
        {
            var snapshot = service.GetSnapshot();

            Assert.Equal(queued.Job.Id, Assert.Single(snapshot.Jobs).Id);
            Assert.Equal(TranscriptionJobStatus.Queued, snapshot.Jobs[0].Status);
        }
        finally
        {
            File.Delete(context.Folder);
            Directory.Move(offlineFolder, context.Folder);
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task DeleteJobsForRecording_RejectsActiveJobThenDeletesTerminalHistoryAndCache()
    {
        var context = CreateContext();
        var recording = context.AddRecording("Delete queue history");
        var stages = new ConcurrentQueue<TranscriptionQueueStage>();
        var service = CreateService(
            context,
            new FakeAIService(),
            new FakeAudioPreparer(),
            _ => false);
        service.StateChanged += (_, args) => stages.Enqueue(args.Stage);
        var queued = service.Enqueue(recording, AIProvider.OpenAI);

        Assert.Throws<InvalidOperationException>(() =>
            service.DeleteJobsForRecording(recording.Id));
        Assert.True(service.Cancel(queued.Job.Id));
        Assert.True(service.DeleteJobsForRecording(recording.Id));

        Assert.Empty(context.JobStore.LoadAll());
        Assert.Empty(service.GetSnapshot().Jobs);
        Assert.Contains(TranscriptionQueueStage.Removed, stages);
        Assert.False(service.DeleteJobsForRecording(recording.Id));
        await service.DisposeAsync();
    }

    [Fact]
    public async Task RefreshFromStore_ImportsJobsPersistedOutsideService()
    {
        var context = CreateContext();
        var recording = context.AddRecording("External job");
        var service = CreateService(
            context,
            new FakeAIService(),
            new FakeAudioPreparer(),
            _ => false);
        Assert.Empty(service.GetSnapshot().Jobs);
        var external = TranscriptionJob.Queue(recording, AIProvider.OpenAI, false);
        context.JobStore.Save(external);

        var snapshot = service.RefreshFromStore();

        Assert.Equal(external.Id, Assert.Single(snapshot.Jobs).Id);
        Assert.Equal(external.Id, Assert.Single(service.GetSnapshot().Jobs).Id);
        await service.DisposeAsync();
    }

    private QueueTestContext CreateContext()
    {
        var folder = Path.Combine(root, Guid.NewGuid().ToString("N"), "library");
        Directory.CreateDirectory(folder);
        return new QueueTestContext(folder);
    }

    private static TranscriptionQueueService CreateService(
        QueueTestContext context,
        IAIService ai,
        ITranscriptionAudioPreparer preparer,
        Func<AIProvider, bool> providerReady)
    {
        return new TranscriptionQueueService(
            context.Library,
            context.JobStore,
            ai,
            providerReady,
            preparer,
            new TranscriptionQueueOptions
            {
                GenerateAutomaticTitles = true,
                TitleTimeout = TimeSpan.FromSeconds(2)
            });
    }

    private static void SetQueueTime(TranscriptionJobStore store, Guid jobId, DateTimeOffset queuedAt)
    {
        var job = Job(store.LoadAll(), jobId);
        job.QueuedAt = queuedAt;
        job.UpdatedAt = queuedAt;
        store.Save(job);
    }

    private static TranscriptionJob Job(IEnumerable<TranscriptionJob> jobs, Guid id)
    {
        return Assert.Single(jobs, job => job.Id == id);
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

    private sealed class QueueTestContext(string folder)
    {
        private int sourceIndex;

        public string Folder { get; } = folder;
        public RecordingLibrary Library { get; } = new(folder);
        public TranscriptionJobStore JobStore { get; } = new(folder);

        public RecordingItem AddRecording(string name)
        {
            var importFolder = Path.Combine(Path.GetDirectoryName(Folder)!, "imports");
            Directory.CreateDirectory(importFolder);
            var source = Path.Combine(importFolder, $"source-{Interlocked.Increment(ref sourceIndex)}.mp3");
            File.WriteAllBytes(source, [1, 2, 3, 4]);
            return Library.ImportAudio(source, name, durationSeconds: 120);
        }
    }

    private sealed class FakeAudioPreparer : ITranscriptionAudioPreparer
    {
        private readonly ConcurrentQueue<Guid> preparedRecordingIds = new();
        private int disposeCount;

        public IReadOnlyList<Guid> PreparedRecordingIds => preparedRecordingIds.ToList();
        public int DisposeCount => Volatile.Read(ref disposeCount);
        public string? CompressionWarning { get; init; }

        public Task<IPreparedTranscriptionAudio> PrepareAsync(
            RecordingItem recording,
            TranscriptionJob job,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            preparedRecordingIds.Enqueue(recording.Id);
            return Task.FromResult<IPreparedTranscriptionAudio>(
                new FakePreparedAudio(
                    recording.AudioPath,
                    () => Interlocked.Increment(ref disposeCount),
                    CompressionWarning));
        }
    }

    private sealed class NonCancellableBlockingAudioPreparer : ITranscriptionAudioPreparer
    {
        public TaskCompletionSource Started { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IPreparedTranscriptionAudio> PrepareAsync(
            RecordingItem recording,
            TranscriptionJob job,
            CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Release.Task;
            return new FakePreparedAudio(recording.AudioPath, () => { });
        }
    }

    private sealed class FakePreparedAudio(
        string filePath,
        Action onDispose,
        string? compressionWarning = null) : IPreparedTranscriptionAudio
    {
        private int disposed;

        public string FilePath { get; } = filePath;
        public bool WasTrimmed => false;
        public bool WasCompressed => false;
        public string? CompressionWarning { get; } = compressionWarning;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                onDispose();
            }
        }
    }

    private sealed class FakeAIService : IAIService
    {
        private Func<string, AIProvider, CancellationToken, Task<TranscribeResponse>>? transcribe;
        private int titleCallCount;
        private int transcriptionCallCount;

        public TranscribeResponse Response { get; init; } = new()
        {
            Text = "Transcript",
            Provider = AIProvider.OpenAI
        };

        public string GeneratedTitle { get; init; } = "Generated title";
        public int TitleCallCount => Volatile.Read(ref titleCallCount);
        public int TranscriptionCallCount => Volatile.Read(ref transcriptionCallCount);
        public AIProvider? LastTitleProvider { get; private set; }
        public TaskCompletionSource TranscriptionStarted { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public static FakeAIService Blocking()
        {
            var service = new FakeAIService();
            service.transcribe = async (_, _, cancellationToken) =>
            {
                service.TranscriptionStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return service.Response;
            };
            return service;
        }

        public static FakeAIService BlockFirstThenSucceed()
        {
            var service = new FakeAIService();
            var callCount = 0;
            service.transcribe = async (_, _, cancellationToken) =>
            {
                if (Interlocked.Increment(ref callCount) == 1)
                {
                    service.TranscriptionStarted.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }

                return service.Response;
            };
            return service;
        }

        public Task<TranscribeResponse> TranscribeAsync(
            string audioPath,
            AIProvider provider,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref transcriptionCallCount);
            return transcribe?.Invoke(audioPath, provider, cancellationToken)
                ?? Task.FromResult(Response);
        }

        public Task<SummarizeResponse> SummarizeAsync(
            string transcript,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new SummarizeResponse { Markdown = transcript });
        }

        public Task<string> GenerateTitleAsync(
            string transcript,
            AIProvider provider,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref titleCallCount);
            LastTitleProvider = provider;
            return Task.FromResult(GeneratedTitle);
        }
    }
}
