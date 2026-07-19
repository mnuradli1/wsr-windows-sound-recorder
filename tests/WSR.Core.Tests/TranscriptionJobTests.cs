using WSR.Core.Models;

namespace WSR.Core.Tests;

public sealed class TranscriptionJobTests
{
    [Fact]
    public void Queue_NormalizesTrimRangeAndIncrementsAttempt()
    {
        var recording = Recording(durationSeconds: 60);

        var job = TranscriptionJob.Queue(
            recording,
            AIProvider.OpenAI,
            replacingExistingTranscript: true,
            previousAttemptCount: 2,
            trimStartSeconds: 0,
            trimEndSeconds: 59.95);

        Assert.Equal(TranscriptionJobStatus.Queued, job.Status);
        Assert.Equal(3, job.AttemptCount);
        Assert.True(job.ReplacingExistingTranscript);
        Assert.Null(job.TrimStartSeconds);
        Assert.Null(job.TrimEndSeconds);
    }

    [Fact]
    public void StateTransitions_ClearStaleCompletionAndErrorValues()
    {
        var job = TranscriptionJob.Queue(Recording(), AIProvider.ElevenLabs, false);
        job.MarkFailed("network unavailable");

        job.MarkRunning();

        Assert.Equal(TranscriptionJobStatus.Running, job.Status);
        Assert.Null(job.ErrorMessage);
        Assert.Null(job.CompletedAt);

        job.MarkCompleted("meeting.transcript.txt");

        Assert.Equal(TranscriptionJobStatus.Completed, job.Status);
        Assert.Equal("meeting.transcript.txt", job.TranscriptFileName);
        Assert.NotNull(job.CompletedAt);
        Assert.Null(job.ErrorMessage);
    }

    [Fact]
    public void InterruptedJob_RequeuesWithOriginalFifoPosition()
    {
        var job = TranscriptionJob.Queue(Recording(), AIProvider.OpenAI, false);
        var queuedAt = job.QueuedAt;
        job.MarkRunning();

        job.RequeueAfterInterruption();

        Assert.Equal(TranscriptionJobStatus.Queued, job.Status);
        Assert.Equal(queuedAt, job.QueuedAt);
        Assert.Contains("queued again", job.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Null(job.CompletedAt);
    }

    [Fact]
    public void Cancellation_IsTerminalAndRecordsReason()
    {
        var job = TranscriptionJob.Queue(Recording(), AIProvider.OpenAI, false);

        job.MarkCancelled("Stopped during shutdown.");

        Assert.Equal(TranscriptionJobStatus.Cancelled, job.Status);
        Assert.NotNull(job.CompletedAt);
        Assert.Equal("Stopped during shutdown.", job.ErrorMessage);
    }

    private static RecordingItem Recording(double durationSeconds = 30)
    {
        return new RecordingItem(
            new RecordingMetadata
            {
                Id = Guid.Parse("a7fc3fb3-d1a5-4dce-8ea6-668a2f407acc"),
                DisplayName = "Planning",
                AudioFileName = "Planning.wav",
                DurationSeconds = durationSeconds
            },
            Path.GetTempPath());
    }
}
