using System.IO.Compression;
using System.Security;
using System.Text;
using WSR.Core.Models;

namespace WSR.Core.Storage;

public static class TranscriptExporter
{
    public static string Export(
        RecordingItem recording,
        string transcriptText,
        IReadOnlyList<TranscriptSegment> segments,
        TranscriptExportFormat format)
    {
        var basePath = Path.Combine(recording.FolderPath, recording.DisplayName);
        return format switch
        {
            TranscriptExportFormat.Markdown => WriteText($"{basePath}.export.md", Markdown(recording, transcriptText, segments)),
            TranscriptExportFormat.Text => WriteText($"{basePath}.export.txt", PlainText(recording, transcriptText, segments)),
            TranscriptExportFormat.Srt => WriteText($"{basePath}.export.srt", Srt(segments)),
            TranscriptExportFormat.Docx => WriteDocx($"{basePath}.export.docx", recording, transcriptText, segments),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, null)
        };
    }

    public static string PreviewText(
        RecordingItem recording,
        string transcriptText,
        IReadOnlyList<TranscriptSegment> segments,
        TranscriptExportFormat format)
    {
        return format switch
        {
            TranscriptExportFormat.Markdown => Markdown(recording, transcriptText, segments),
            TranscriptExportFormat.Text => PlainText(recording, transcriptText, segments),
            TranscriptExportFormat.Srt => Srt(segments),
            TranscriptExportFormat.Docx => PlainText(recording, transcriptText, segments),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, null)
        };
    }

    private static string WriteText(string path, string value)
    {
        File.WriteAllText(path, value, Encoding.UTF8);
        return path;
    }

    private static string Markdown(RecordingItem recording, string transcriptText, IReadOnlyList<TranscriptSegment> segments)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"# {recording.DisplayName}");
        builder.AppendLine();
        builder.AppendLine($"- Source: {recording.Source.ToDisplayName()}");
        builder.AppendLine($"- Recorded: {recording.StartedAt.LocalDateTime:yyyy-MM-dd HH:mm}");
        builder.AppendLine($"- Duration: {TimeSpan.FromSeconds(recording.DurationSeconds):hh\\:mm\\:ss}");
        builder.AppendLine();
        builder.AppendLine("## Transcript");
        builder.AppendLine();
        if (segments.Count > 0)
        {
            foreach (var segment in segments)
            {
                builder.AppendLine($"### {Timestamp(segment.StartTime)} {segment.Speaker}");
                builder.AppendLine(segment.Text.Trim());
                builder.AppendLine();
            }
        }
        else
        {
            builder.AppendLine(transcriptText.Trim());
        }

        return builder.ToString();
    }

    private static string PlainText(RecordingItem recording, string transcriptText, IReadOnlyList<TranscriptSegment> segments)
    {
        var builder = new StringBuilder();
        builder.AppendLine(recording.DisplayName);
        builder.AppendLine(new string('=', recording.DisplayName.Length));
        builder.AppendLine();
        if (segments.Count > 0)
        {
            foreach (var segment in segments)
            {
                builder.AppendLine($"[{Timestamp(segment.StartTime)}] {segment.Speaker}:");
                builder.AppendLine(segment.Text.Trim());
                builder.AppendLine();
            }
        }
        else
        {
            builder.AppendLine(transcriptText.Trim());
        }

        return builder.ToString();
    }

    private static string Srt(IReadOnlyList<TranscriptSegment> segments)
    {
        var builder = new StringBuilder();
        var index = 1;
        foreach (var segment in segments.Where(segment => !string.IsNullOrWhiteSpace(segment.Text)))
        {
            var start = TimeSpan.FromSeconds(Math.Max(0, segment.StartTime ?? 0));
            var end = TimeSpan.FromSeconds(Math.Max(start.TotalSeconds + 1, segment.EndTime ?? start.TotalSeconds + 3));
            builder.AppendLine(index.ToString());
            builder.AppendLine($"{SrtTimestamp(start)} --> {SrtTimestamp(end)}");
            builder.AppendLine($"{segment.Speaker}: {segment.Text.Trim()}");
            builder.AppendLine();
            index += 1;
        }

        return builder.ToString();
    }

    private static string WriteDocx(
        string path,
        RecordingItem recording,
        string transcriptText,
        IReadOnlyList<TranscriptSegment> segments)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        AddEntry(archive, "[Content_Types].xml", """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
  <Default Extension="xml" ContentType="application/xml"/>
  <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
</Types>
""");
        AddEntry(archive, "_rels/.rels", """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>
</Relationships>
""");
        AddEntry(archive, "word/document.xml", DocxDocument(recording, transcriptText, segments));
        return path;
    }

    private static string DocxDocument(RecordingItem recording, string transcriptText, IReadOnlyList<TranscriptSegment> segments)
    {
        var paragraphs = new List<string>
        {
            Paragraph(recording.DisplayName, bold: true),
            Paragraph($"Source: {recording.Source.ToDisplayName()}"),
            Paragraph($"Recorded: {recording.StartedAt.LocalDateTime:yyyy-MM-dd HH:mm}"),
            Paragraph("Transcript", bold: true)
        };

        if (segments.Count > 0)
        {
            foreach (var segment in segments)
            {
                paragraphs.Add(Paragraph($"[{Timestamp(segment.StartTime)}] {segment.Speaker}", bold: true));
                paragraphs.Add(Paragraph(segment.Text));
            }
        }
        else
        {
            foreach (var line in transcriptText.Split('\n'))
            {
                paragraphs.Add(Paragraph(line.TrimEnd('\r')));
            }
        }

        return $$"""
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
  <w:body>
    {{string.Join(Environment.NewLine, paragraphs)}}
  </w:body>
</w:document>
""";
    }

    private static string Paragraph(string text, bool bold = false)
    {
        var escaped = SecurityElement.Escape(text) ?? "";
        var runProperties = bold ? "<w:rPr><w:b/></w:rPr>" : "";
        return $"<w:p><w:r>{runProperties}<w:t xml:space=\"preserve\">{escaped}</w:t></w:r></w:p>";
    }

    private static void AddEntry(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, Encoding.UTF8);
        writer.Write(content);
    }

    private static string Timestamp(double? seconds)
    {
        var value = TimeSpan.FromSeconds(Math.Max(0, seconds ?? 0));
        return value.TotalHours >= 1 ? value.ToString(@"h\:mm\:ss") : value.ToString(@"m\:ss");
    }

    private static string SrtTimestamp(TimeSpan value)
    {
        return $"{(int)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00},{value.Milliseconds:000}";
    }
}
