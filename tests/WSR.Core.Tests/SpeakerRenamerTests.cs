using WSR.Core.Models;
using WSR.Core.Storage;

namespace WSR.Core.Tests;

public sealed class SpeakerRenamerTests
{
    [Fact]
    public void Rename_UpdatesMatchingSegmentsAndCanonicalTranscriptHeadersCaseInsensitively()
    {
        var transcript = "Speaker 1:\nWelcome everyone.\n\nSpeaker 2:\nThanks Speaker 1 for hosting!\n\nSpeaker 1:\nLet's begin.";
        var segments = new List<TranscriptSegment>
        {
            new() { Speaker = "Speaker 1", StartTime = 0, EndTime = 2, Text = "Welcome everyone." },
            new() { Speaker = "Speaker 2", StartTime = 2, EndTime = 5, Text = "Thanks Speaker 1 for hosting!" },
            new() { Speaker = "speaker 1", StartTime = 5, EndTime = 7, Text = "Let's begin." }
        };

        var (updatedText, updatedSegments, replaced) = SpeakerRenamer.Rename(
            transcript,
            segments,
            "Speaker 1",
            "Adli");

        Assert.Equal(2, replaced);
        Assert.Equal("Adli", updatedSegments[0].Speaker);
        Assert.Equal("Speaker 2", updatedSegments[1].Speaker);
        Assert.Equal("Adli", updatedSegments[2].Speaker);
        Assert.Contains("Adli:\nWelcome everyone.", updatedText);
        Assert.Contains("Adli:\nLet's begin.", updatedText);
        // Spoken mention inside another speaker's sentence is intentionally preserved.
        Assert.Contains("Thanks Speaker 1 for hosting!", updatedText);
    }
}
