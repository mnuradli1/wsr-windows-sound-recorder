using System.Text;
using WSR.Core.Models;
using WSR.Core.Storage;

namespace WSR.Core.Tests;

public sealed class V50CoreFeaturesTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"wsr-v50-core-{Guid.NewGuid():N}");

    [Fact]
    public void ActionItemsTracker_ExtractsAndTogglesAcrossMeetingsAtomically()
    {
        var library = new RecordingLibrary(root);
        var tempWav = Path.Combine(root, "temp.wav");
        Directory.CreateDirectory(root);
        File.WriteAllBytes(tempWav, new byte[128]);
        var rec = library.FinishRecording(tempWav, "Weekly Sync", AudioSource.MicAndSystem, DateTimeOffset.UtcNow.AddMinutes(-30), DateTimeOffset.UtcNow);
        library.WriteSummary("## Brief Summary\nGood sync.\n\n## Action Items\n- Prepare Q4 budget\n- [x] Send slides\n- None\n", rec);

        var loaded = library.LoadRecordings();
        var items = ActionItemsTracker.LoadAll(loaded);

        Assert.Equal(2, items.Count);
        Assert.Contains(items, i => i.Text == "Prepare Q4 budget" && !i.IsCompleted);
        Assert.Contains(items, i => i.Text == "Send slides" && i.IsCompleted);

        var openItem = items.Single(i => i.Text == "Prepare Q4 budget");
        Assert.True(ActionItemsTracker.ToggleItem(openItem, completed: true));

        var reloaded = ActionItemsTracker.LoadAll(loaded);
        Assert.All(reloaded, i => Assert.True(i.IsCompleted));
    }

    [Fact]
    public void TranscriptExporter_WritesHtmlAndValidPdfExecutiveRecaps()
    {
        var library = new RecordingLibrary(root);
        var tempWav = Path.Combine(root, "recap.wav");
        Directory.CreateDirectory(root);
        File.WriteAllBytes(tempWav, new byte[128]);
        var rec = library.FinishRecording(tempWav, "Executive Review", AudioSource.MicAndSystem, DateTimeOffset.UtcNow.AddHours(-2), DateTimeOffset.UtcNow);
        rec.Metadata.Chapters = [new RecordingChapter { TimestampSeconds = 0, Title = "Intro" }, new RecordingChapter { TimestampSeconds = 125, Title = "Budget" }];
        rec.Metadata.Bookmarks = [new RecordingBookmark { TimestampSeconds = 60, Label = "Key Decision", Note = "Approved" }];
        rec.Metadata.Tags = ["exec", "q4"];
        rec = library.UpdateMetadata(rec);

        var htmlPath = TranscriptExporter.Export(rec, "Hello everyone, budget approved.", [], TranscriptExportFormat.HtmlRecap, TranscriptExportLabels.English, "## Summary\n- Approved");
        Assert.True(File.Exists(htmlPath));
        var html = File.ReadAllText(htmlPath);
        Assert.Contains("<!DOCTYPE html>", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Executive Review", html);
        Assert.Contains("Key Decision", html);
        Assert.Contains("Budget", html);

        var pdfPath = TranscriptExporter.Export(rec, "Hello everyone, budget approved.", [], TranscriptExportFormat.PdfRecap, TranscriptExportLabels.English, "## Summary\n- Approved");
        Assert.True(File.Exists(pdfPath));
        var pdfBytes = File.ReadAllBytes(pdfPath);
        var pdfAscii = Encoding.ASCII.GetString(pdfBytes);
        Assert.StartsWith("%PDF-1.4", pdfAscii, StringComparison.Ordinal);
        Assert.EndsWith("%%EOF", pdfAscii, StringComparison.Ordinal);
        Assert.Contains("Executive Review", pdfAscii);
    }

    [Fact]
    public void RecordingLibrary_LoadsOffloadedRecordingEvenWhenLocalAudioIsRemoved()
    {
        var library = new RecordingLibrary(root);
        var tempWav = Path.Combine(root, "offload.wav");
        Directory.CreateDirectory(root);
        File.WriteAllBytes(tempWav, new byte[128]);
        var rec = library.FinishRecording(tempWav, "Archived Meeting", AudioSource.Microphone, DateTimeOffset.UtcNow.AddDays(-40), DateTimeOffset.UtcNow.AddDays(-40).AddHours(1));
        library.WriteTranscript("Searchable transcript text.", rec);

        rec.Metadata.IsAudioOffloaded = true;
        rec.Metadata.CloudSyncStatus = CloudSyncStatus.OffloadedToCloud;
        library.UpdateMetadata(rec);
        File.Delete(rec.AudioPath);

        var loaded = library.LoadRecordings();
        var item = Assert.Single(loaded);
        Assert.True(item.IsAudioOffloaded);
        Assert.False(item.HasLocalAudio);
        Assert.True(item.HasTranscript);
        Assert.Equal("R2 Cloud", item.CloudSyncBadgeText);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
    }
}
