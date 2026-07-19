using WSR.Core.Storage;

namespace WSR.Core.Tests;

public sealed class TranscriptClipboardTextTests
{
    [Fact]
    public void Compose_IncludesAvailableSectionsInReadingOrder()
    {
        var result = TranscriptClipboardText.Compose(
            "Transcript",
            "  First line.  ",
            "Summary",
            "  Decision made.  ");

        Assert.Equal(
            $"Transcript{Environment.NewLine}First line.{Environment.NewLine}{Environment.NewLine}" +
            $"Summary{Environment.NewLine}Decision made.",
            result);
    }

    [Theory]
    [InlineData("", "Summary only", "Summary\nSummary only")]
    [InlineData("Transcript only", "", "Transcript\nTranscript only")]
    [InlineData("  ", null, "")]
    public void Compose_OmitsBlankSections(string? transcript, string? summary, string expected)
    {
        var result = TranscriptClipboardText.Compose("Transcript", transcript, "Summary", summary);

        Assert.Equal(expected.Replace("\n", Environment.NewLine), result);
    }
}
