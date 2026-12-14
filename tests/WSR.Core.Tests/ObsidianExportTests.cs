using System.IO.Compression;
using WSR.Core.Models;
using WSR.Core.Storage;

namespace WSR.Core.Tests;

public sealed class ObsidianExportTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"wsr-obsidian-tests-{Guid.NewGuid():N}");

    [Fact]
    public void ExportToObsidianVault_WritesYamlFrontmatterSummaryBookmarksAndTranscript()
    {
        var vaultDir = Path.Combine(root, "vault");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(vaultDir);

        var metadata = new RecordingMetadata
        {
            Id = Guid.NewGuid(),
            StorageKey = "recording-0001",
            DisplayName = "Weekly Architecture Sync",
            Source = AudioSource.MicAndSystem,
            AudioFileName = "recording-0001.m4a",
            StartedAt = new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero),
            EndedAt = new DateTimeOffset(2026, 12, 14, 9, 30, 0, TimeSpan.Zero),
            DurationSeconds = 1800,
            IsFavorite = true,
            Tags = ["architecture", "q4"],
            Bookmarks =
            [
                new RecordingBookmark { TimestampSeconds = 125, Label = "Decision", Note = "Use Cloudflare R2" }
            ]
        };
        var item = new RecordingItem(metadata, root);

        var exportedPath = TranscriptExporter.ExportToObsidianVault(
            item,
            vaultDir,
            "Me:\nLet's ship v4.4.",
            "## Brief Summary\n- Shipped v4.4 cleanly.");

        Assert.True(File.Exists(exportedPath));
        var content = File.ReadAllText(exportedPath);
        Assert.StartsWith("---", content);
        Assert.Contains("favorite: true", content);
        Assert.Contains("  - architecture", content);
        Assert.Contains("## Brief Summary", content);
        Assert.Contains("## Bookmarks", content);
        Assert.Contains("[2:05] **Decision** — Use Cloudflare R2", content);
        Assert.Contains("Let's ship v4.4.", content);
    }

    [Fact]
    public void ExportDocx_WithSummaryIncludesSummarySectionInDocumentXml()
    {
        Directory.CreateDirectory(root);
        var metadata = new RecordingMetadata
        {
            Id = Guid.NewGuid(),
            StorageKey = "recording-0002",
            DisplayName = "Product Review",
            Source = AudioSource.Microphone,
            AudioFileName = "recording-0002.wav",
            StartedAt = DateTimeOffset.UtcNow,
            EndedAt = DateTimeOffset.UtcNow.AddMinutes(5),
            DurationSeconds = 300
        };
        var item = new RecordingItem(metadata, root);

        var docxPath = TranscriptExporter.Export(
            item,
            "Hello world transcript",
            [],
            TranscriptExportFormat.Docx,
            TranscriptExportLabels.English,
            summaryMarkdown: "## Brief Summary\n- Key takeaway");

        using var archive = ZipFile.OpenRead(docxPath);
        var entry = archive.GetEntry("word/document.xml");
        Assert.NotNull(entry);
        using var reader = new StreamReader(entry!.Open());
        var xml = reader.ReadToEnd();
        Assert.Contains("Summary", xml);
        Assert.Contains("Key takeaway", xml);
        Assert.Contains("Hello world transcript", xml);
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
        catch
        {
        }
    }
}
