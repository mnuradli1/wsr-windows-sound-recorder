using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using WSR.Core.Models;
using WSR.Core.Storage;

namespace WSR.Core.Tests;

public sealed class TranscriptExporterTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        $"wsr-export-tests-{Guid.NewGuid():N}");

    [Fact]
    public void PreviewText_MatchesMarkdownTextAndSrtSnapshots()
    {
        var recording = Recording();
        var segments = Segments();
        const string transcript = "Edited <canonical> transcript\nSecond edited line";

        var markdown = NormalizeNewLines(TranscriptExporter.PreviewText(
            recording,
            transcript,
            segments,
            TranscriptExportFormat.Markdown));
        var text = NormalizeNewLines(TranscriptExporter.PreviewText(
            recording,
            transcript,
            segments,
            TranscriptExportFormat.Text));
        var srt = NormalizeNewLines(TranscriptExporter.PreviewText(
            recording,
            "unused",
            segments,
            TranscriptExportFormat.Srt));

        Assert.Equal(
            "# Planning & Review\n\n" +
            "- Source: Mic\n" +
            "- Recorded: 2026-07-14 09:00\n" +
            "- Duration: 00:01:30\n\n" +
            "## Transcript\n\n" +
            "Edited <canonical> transcript\n" +
            "Second edited line\n",
            markdown);
        Assert.Equal(
            "Planning & Review\n" +
            "=================\n\n" +
            "Edited <canonical> transcript\n" +
            "Second edited line\n",
            text);
        Assert.Equal(
            "1\n" +
            "00:00:01,250 --> 00:00:02,250\n" +
            "Alex & Sam: First <decision>\n\n" +
            "2\n" +
            "00:01:05,000 --> 00:01:08,500\n" +
            "Sam: Second \"item\"\n\n",
            srt);
    }

    [Fact]
    public void Export_WritesAllFourFormatsAndDocxEscapesXml()
    {
        var recording = Recording();
        var segments = Segments();
        const string transcript = "Edited & <canonical> \"transcript\"\nSecond edited line";

        var paths = Enum.GetValues<TranscriptExportFormat>()
            .ToDictionary(
                format => format,
                format => TranscriptExporter.Export(recording, transcript, segments, format));

        Assert.All(paths.Values, path => Assert.True(File.Exists(path), path));
        Assert.Equal(
            TranscriptExporter.PreviewText(recording, transcript, segments, TranscriptExportFormat.Markdown),
            File.ReadAllText(paths[TranscriptExportFormat.Markdown], Encoding.UTF8));
        Assert.Equal(
            TranscriptExporter.PreviewText(recording, transcript, segments, TranscriptExportFormat.Text),
            File.ReadAllText(paths[TranscriptExportFormat.Text], Encoding.UTF8));
        Assert.Equal(
            TranscriptExporter.PreviewText(recording, transcript, segments, TranscriptExportFormat.Srt),
            File.ReadAllText(paths[TranscriptExportFormat.Srt], Encoding.UTF8));

        using var archive = ZipFile.OpenRead(paths[TranscriptExportFormat.Docx]);
        var documentEntry = Assert.Single(archive.Entries, entry => entry.FullName == "word/document.xml");
        using var reader = new StreamReader(documentEntry.Open(), Encoding.UTF8);
        var documentXml = reader.ReadToEnd();
        _ = XDocument.Parse(documentXml);
        Assert.Contains("Planning &amp; Review", documentXml, StringComparison.Ordinal);
        Assert.Contains("Edited &amp; &lt;canonical&gt; &quot;transcript&quot;", documentXml, StringComparison.Ordinal);
        Assert.Contains("Second edited line", documentXml, StringComparison.Ordinal);
        Assert.DoesNotContain("Alex &amp; Sam", documentXml, StringComparison.Ordinal);
        Assert.DoesNotContain("First &lt;decision&gt;", documentXml, StringComparison.Ordinal);
    }

    [Fact]
    public void SrtPreview_UsesSequentialIndexesAndSafeDefaultTimes()
    {
        var recording = Recording();
        var segments = new[]
        {
            new TranscriptSegment
            {
                Speaker = "Alex",
                StartTime = 1.25,
                EndTime = 0.5,
                Text = "First item"
            },
            new TranscriptSegment
            {
                Speaker = "Ignored",
                StartTime = 10,
                EndTime = 11,
                Text = "   "
            },
            new TranscriptSegment
            {
                Speaker = "Sam",
                StartTime = 65,
                EndTime = 68.5,
                Text = "Second item"
            }
        };

        var preview = TranscriptExporter.PreviewText(
            recording,
            "unused",
            segments,
            TranscriptExportFormat.Srt);

        Assert.Contains("1\r\n00:00:01,250 --> 00:00:02,250", NormalizeWindowsNewLines(preview));
        Assert.Contains("2\r\n00:01:05,000 --> 00:01:08,500", NormalizeWindowsNewLines(preview));
        Assert.DoesNotContain("Ignored", preview);
    }

    [Fact]
    public void PreviewText_UsesSuppliedLocalizedHeadings()
    {
        var preview = TranscriptExporter.PreviewText(
            Recording(),
            "Isi transkrip",
            [],
            TranscriptExportFormat.Markdown,
            new TranscriptExportLabels("Sumber", "Direkam", "Durasi", "Transkrip"));

        Assert.Contains("- Sumber: Mic", preview, StringComparison.Ordinal);
        Assert.Contains("- Direkam: 2026-07-14 09:00", preview, StringComparison.Ordinal);
        Assert.Contains("- Durasi: 00:01:30", preview, StringComparison.Ordinal);
        Assert.Contains("## Transkrip", preview, StringComparison.Ordinal);
    }

    [Fact]
    public void PreviewText_UsesSuppliedLocalizedSourceValue()
    {
        var preview = TranscriptExporter.PreviewText(
            Recording(),
            "Isi transkrip",
            [],
            TranscriptExportFormat.Markdown,
            new TranscriptExportLabels("Sumber", "Direkam", "Durasi", "Transkrip", "Mikrofon"));

        Assert.Contains("- Sumber: Mikrofon", preview, StringComparison.Ordinal);
        Assert.DoesNotContain("- Sumber: Mic", preview, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private IReadOnlyList<TranscriptSegment> Segments() =>
    [
        new TranscriptSegment
        {
            Speaker = "Alex & Sam",
            StartTime = 1.25,
            EndTime = 0.5,
            Text = "First <decision>"
        },
        new TranscriptSegment
        {
            Speaker = "Sam",
            StartTime = 65,
            EndTime = 68.5,
            Text = "Second \"item\""
        }
    ];

    private static string NormalizeNewLines(string value) =>
        value.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string NormalizeWindowsNewLines(string value) =>
        NormalizeNewLines(value).Replace("\n", "\r\n", StringComparison.Ordinal);

    private RecordingItem Recording()
    {
        Directory.CreateDirectory(root);
        var localStartedAt = new DateTime(2026, 7, 14, 9, 0, 0, DateTimeKind.Unspecified);
        return new RecordingItem(
            new RecordingMetadata
            {
                DisplayName = "Planning & Review",
                AudioFileName = "Planning & Review.wav",
                Source = AudioSource.Microphone,
                StartedAt = new DateTimeOffset(
                    localStartedAt,
                    TimeZoneInfo.Local.GetUtcOffset(localStartedAt)),
                DurationSeconds = 90
            },
            root);
    }
}
