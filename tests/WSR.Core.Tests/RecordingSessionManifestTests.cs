using WSR.Core.Models;

namespace WSR.Core.Tests;

public sealed class RecordingSessionManifestTests
{
    [Fact]
    public void FinishingActiveSegment_PreservesSegmentAndPauseState()
    {
        var startedAt = new DateTimeOffset(2026, 7, 14, 9, 0, 0, TimeSpan.Zero);
        var endedAt = startedAt.AddSeconds(12.5);
        var manifest = new RecordingSessionManifest
        {
            Source = AudioSource.MicAndSystem,
            RequestedName = "Planning"
        };

        manifest.StartActiveSegment(
            ".segment-001.wav",
            startedAt,
            microphoneFileName: ".segment-001.microphone.wav",
            systemFileName: ".segment-001.system.wav");
        manifest.FinishActiveSegment(endedAt, 12.5, RecordingPauseReason.SystemSleep);

        var segment = Assert.Single(manifest.CompletedSegments);
        Assert.Equal(".segment-001.wav", segment.FileName);
        Assert.Equal(startedAt, segment.StartedAt);
        Assert.Equal(endedAt, segment.EndedAt);
        Assert.Equal(".segment-001.microphone.wav", segment.MicrophoneFileName);
        Assert.Equal(".segment-001.system.wav", segment.SystemFileName);
        Assert.Null(manifest.ActiveSegment);
        Assert.Equal(12.5, manifest.AccumulatedActiveDuration);
        Assert.Equal(RecordingPauseReason.SystemSleep, manifest.PauseReason);
    }

    [Fact]
    public void FinalizationState_IsExplicitUntilCommitCompletes()
    {
        var manifest = new RecordingSessionManifest();

        manifest.MarkFinalizing();

        Assert.Equal(RecordingSessionState.Finalizing, manifest.State);

        manifest.MarkCommitted();

        Assert.Equal(RecordingSessionState.Committed, manifest.State);
    }

    [Fact]
    public void StartingNewSegment_ClearsPreviousPauseReason()
    {
        var manifest = new RecordingSessionManifest
        {
            PauseReason = RecordingPauseReason.Manual
        };

        manifest.StartActiveSegment(".segment-002.wav", DateTimeOffset.UtcNow);

        Assert.Null(manifest.PauseReason);
        Assert.NotNull(manifest.ActiveSegment);
    }
}
