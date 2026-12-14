using WSR.Core.Models;
using WSR.Services.AI;
using WSR.Services.Audio;

namespace WSR.Services.Tests;

public sealed class V50ServicesFeaturesTests
{
    [Fact]
    public void SilenceAutoPauseTracker_TriggersOnlyAfterContinuousSilenceAndResetsOnSignal()
    {
        var tracker = new SilenceAutoPauseTracker(silenceThreshold: 0.015f);
        var start = DateTimeOffset.UtcNow;
        var limit = TimeSpan.FromMinutes(12);

        Assert.False(tracker.Update(0.002f, 0.001f, limit, start, out _));
        Assert.False(tracker.Update(0.002f, 0.001f, limit, start.AddMinutes(11), out _));
        // Signal interrupts silence -> resets timer
        Assert.False(tracker.Update(0.25f, 0.001f, limit, start.AddMinutes(11.5), out _));
        Assert.False(tracker.Update(0.001f, 0.001f, limit, start.AddMinutes(20), out _));
        // Full 12 minutes of uninterrupted silence triggers once
        Assert.True(tracker.Update(0.001f, 0.001f, limit, start.AddMinutes(33), out var elapsed));
        Assert.True(elapsed >= limit);
        // Does not re-trigger repeatedly for the same silent span
        Assert.False(tracker.Update(0.001f, 0.001f, limit, start.AddMinutes(34), out _));
    }

    [Fact]
    public void OpenAICompatibleChatProvider_ParsesChaptersAndClickableCitations()
    {
        var chapterText = """
            [00:00:00] Intro & Agenda
            [00:14:30] Q3 Budget Review
            [01:05:10] Final Decisions
            """;
        var chapters = OpenAICompatibleChatProvider.ParseChaptersFromText(chapterText, maxDurationSeconds: 5000);
        Assert.Equal(3, chapters.Count);
        Assert.Equal(0, chapters[0].TimestampSeconds);
        Assert.Equal("Intro & Agenda", chapters[0].Title);
        Assert.Equal(870, chapters[1].TimestampSeconds);
        Assert.Equal(3910, chapters[2].TimestampSeconds);

        var id1 = Guid.NewGuid();
        var meetings = new List<ScopedMeetingContext>
        {
            new(id1, "Meeting 2026-12-14", DateTimeOffset.UtcNow, "Budget approved")
        };
        var answer = "The team approved the Q3 budget [Meeting 2026-12-14 · 01:12:40].";
        var citations = OpenAICompatibleChatProvider.ParseCitations(answer, meetings);

        var citation = Assert.Single(citations);
        Assert.Equal(id1, citation.RecordingId);
        Assert.Equal(4360, citation.TimestampSeconds);
        Assert.Contains("01:12:40", citation.DisplayLabel);
    }
}
