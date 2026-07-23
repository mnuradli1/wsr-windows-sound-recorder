using System.IO.Compression;
using System.Security;
using System.Text;
using WSR.Core.Models;

namespace WSR.Core.Storage;

public sealed record TranscriptExportLabels(
    string Source,
    string Recorded,
    string Duration,
    string Transcript,
    string? SourceValue = null)
{
    public static TranscriptExportLabels English { get; } = new(
        "Source",
        "Recorded",
        "Duration",
        "Transcript");
}

public static class TranscriptExporter
{
    public static string Export(
        RecordingItem recording,
        string transcriptText,
        IReadOnlyList<TranscriptSegment> segments,
        TranscriptExportFormat format)
    {
        return Export(recording, transcriptText, segments, format, TranscriptExportLabels.English);
    }

    public static string Export(
        RecordingItem recording,
        string transcriptText,
        IReadOnlyList<TranscriptSegment> segments,
        TranscriptExportFormat format,
        TranscriptExportLabels labels)
    {
        ArgumentNullException.ThrowIfNull(labels);
        return format switch
        {
            TranscriptExportFormat.Markdown => WriteText(ExportPath(recording, ".export.md"), Markdown(recording, transcriptText, labels)),
            TranscriptExportFormat.Text => WriteText(ExportPath(recording, ".export.txt"), PlainText(recording, transcriptText)),
            TranscriptExportFormat.Srt => WriteText(ExportPath(recording, ".export.srt"), Srt(segments)),
            TranscriptExportFormat.Docx => WriteDocx(ExportPath(recording, ".export.docx"), recording, transcriptText, labels),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, null)
        };
    }

    public static string PreviewText(
        RecordingItem recording,
        string transcriptText,
        IReadOnlyList<TranscriptSegment> segments,
        TranscriptExportFormat format)
    {
        return PreviewText(recording, transcriptText, segments, format, TranscriptExportLabels.English);
    }

    public static string PreviewText(
        RecordingItem recording,
        string transcriptText,
        IReadOnlyList<TranscriptSegment> segments,
        TranscriptExportFormat format,
        TranscriptExportLabels labels)
    {
        ArgumentNullException.ThrowIfNull(labels);
        return format switch
        {
            TranscriptExportFormat.Markdown => Markdown(recording, transcriptText, labels),
            TranscriptExportFormat.Text => PlainText(recording, transcriptText),
            TranscriptExportFormat.Srt => Srt(segments),
            TranscriptExportFormat.Docx => PlainText(recording, transcriptText),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, null)
        };
    }

    private static string WriteText(string path, string value)
    {
        StorageFile.WriteAllText(path, value, Encoding.UTF8);
        return path;
    }

    private static string Markdown(
        RecordingItem recording,
        string transcriptText,
        TranscriptExportLabels labels)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"# {recording.DisplayName}");
        builder.AppendLine();
        builder.AppendLine($"- {labels.Source}: {labels.SourceValue ?? recording.Source.ToDisplayName()}");
        builder.AppendLine($"- {labels.Recorded}: {recording.StartedAt.LocalDateTime:yyyy-MM-dd HH:mm}");
        builder.AppendLine($"- {labels.Duration}: {TimeSpan.FromSeconds(recording.DurationSeconds):hh\\:mm\\:ss}");
        builder.AppendLine();
        builder.AppendLine($"## {labels.Transcript}");
        builder.AppendLine();
        builder.AppendLine(transcriptText.Trim());

        return builder.ToString();
    }

    private static string PlainText(RecordingItem recording, string transcriptText)
    {
        var builder = new StringBuilder();
        builder.AppendLine(recording.DisplayName);
        builder.AppendLine(new string('=', recording.DisplayName.Length));
        builder.AppendLine();
        builder.AppendLine(transcriptText.Trim());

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
        TranscriptExportLabels labels)
    {
        StorageFile.Write(path, stream =>
        {
            using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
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
            AddEntry(archive, "word/document.xml", DocxDocument(recording, transcriptText, labels));
        });
        return path;
    }

    private static string ExportPath(RecordingItem recording, string suffix)
    {
        ArgumentNullException.ThrowIfNull(recording);
        if (!StoragePath.IsSimpleName(recording.DisplayName))
        {
            throw new InvalidDataException("The recording contains an invalid display name.");
        }

        return StoragePath.CombineContained(recording.FolderPath, $"{recording.DisplayName}{suffix}");
    }

    private static string DocxDocument(
        RecordingItem recording,
        string transcriptText,
        TranscriptExportLabels labels)
    {
        var paragraphs = new List<string>
        {
            Paragraph(recording.DisplayName, bold: true),
            Paragraph($"{labels.Source}: {labels.SourceValue ?? recording.Source.ToDisplayName()}"),
            Paragraph($"{labels.Recorded}: {recording.StartedAt.LocalDateTime:yyyy-MM-dd HH:mm}"),
            Paragraph(labels.Transcript, bold: true)
        };

        foreach (var line in transcriptText.Split('\n'))
        {
            paragraphs.Add(Paragraph(line.TrimEnd('\r')));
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
