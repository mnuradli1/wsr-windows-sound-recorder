using System.Text;

namespace WSR.Core.Storage;

/// <summary>
/// Minimal zero-dependency PDF 1.4 writer for executive meeting recaps.
/// Supports multi-page US Letter layout, bold headings, word-wrapped body text,
/// bullet lists, and clean ASCII/Latin-1 encoding with safe fallback.
/// </summary>
public static class ExecutivePdfWriter
{
    private const double PageWidth = 612;
    private const double PageHeight = 792;
    private const double MarginX = 50;
    private const double MarginTop = 54;
    private const double MarginBottom = 54;

    public sealed record PdfLine(string Text, bool IsBold, double FontSize, double SpacingAfter);

    public static void WriteDocument(string outputPath, IReadOnlyList<PdfLine> lines)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(lines);

        var pages = Paginate(lines);
        if (pages.Count == 0)
        {
            pages.Add([" "]);
        }

        // Object layout:
        // 1 = Catalog, 2 = Pages, 3 = Font Regular (Helvetica), 4 = Font Bold (Helvetica-Bold)
        // For each page i: (5 + 2*i) = Page object, (6 + 2*i) = Content stream
        var objects = new List<byte[]>();
        objects.Add(Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"));

        var kidsRefs = string.Join(" ", Enumerable.Range(0, pages.Count).Select(i => $"{5 + i * 2} 0 R"));
        objects.Add(Encoding.ASCII.GetBytes($"<< /Type /Pages /Kids [{kidsRefs}] /Count {pages.Count} >>"));
        objects.Add(Encoding.ASCII.GetBytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"));
        objects.Add(Encoding.ASCII.GetBytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>"));

        for (var i = 0; i < pages.Count; i++)
        {
            var contentObjId = 6 + i * 2;
            var pageObj = $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {PageWidth:0} {PageHeight:0}] /Resources << /Font << /F1 3 0 R /F2 4 0 R >> >> /Contents {contentObjId} 0 R >>";
            objects.Add(Encoding.ASCII.GetBytes(pageObj));

            var streamContent = string.Join("\n", pages[i]);
            var streamBytes = Encoding.Latin1.GetBytes(streamContent);
            using var ms = new MemoryStream();
            var header = Encoding.ASCII.GetBytes($"<< /Length {streamBytes.Length} >>\nstream\n");
            var footer = Encoding.ASCII.GetBytes("\nendstream");
            ms.Write(header);
            ms.Write(streamBytes);
            ms.Write(footer);
            objects.Add(ms.ToArray());
        }

        using var pdf = new MemoryStream();
        var pdfHeader = Encoding.ASCII.GetBytes("%PDF-1.4\n%\xE2\xE3\xCF\xD3\n");
        pdf.Write(pdfHeader);

        var offsets = new List<long>(objects.Count);
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(pdf.Position);
            var prefix = Encoding.ASCII.GetBytes($"{i + 1} 0 obj\n");
            pdf.Write(prefix);
            pdf.Write(objects[i]);
            pdf.Write(Encoding.ASCII.GetBytes("\nendobj\n"));
        }

        var xrefOffset = pdf.Position;
        var xref = new StringBuilder();
        xref.AppendLine($"xref");
        xref.AppendLine($"0 {objects.Count + 1}");
        xref.AppendLine("0000000000 65535 f ");
        foreach (var offset in offsets)
        {
            xref.AppendLine($"{offset:D10} 00000 n ");
        }

        xref.AppendLine("trailer");
        xref.AppendLine($"<< /Size {objects.Count + 1} /Root 1 0 R >>");
        xref.AppendLine("startxref");
        xref.AppendLine(xrefOffset.ToString());
        xref.Append("%%EOF");
        pdf.Write(Encoding.ASCII.GetBytes(xref.ToString()));

        var pdfBytes = pdf.ToArray();
        StorageFile.Write(outputPath, stream => stream.Write(pdfBytes));
    }

    private static List<List<string>> Paginate(IReadOnlyList<PdfLine> lines)
    {
        var pages = new List<List<string>>();
        var current = new List<string>();
        var y = PageHeight - MarginTop;

        foreach (var line in lines)
        {
            var maxChars = Math.Max(32, (int)((PageWidth - MarginX * 2) / (line.FontSize * 0.54)));
            var wrapped = Wrap(line.Text, maxChars);
            var lineHeight = line.FontSize * 1.38;

            foreach (var part in wrapped)
            {
                if (y - lineHeight < MarginBottom)
                {
                    pages.Add(current);
                    current = [];
                    y = PageHeight - MarginTop;
                }

                var fontTag = line.IsBold ? "/F2" : "/F1";
                var escaped = EscapePdfString(part);
                current.Add($"BT {fontTag} {line.FontSize:0.##} Tf {MarginX:0.##} {y:0.##} Td ({escaped}) Tj ET");
                y -= lineHeight;
            }

            y -= line.SpacingAfter;
        }

        if (current.Count > 0)
        {
            pages.Add(current);
        }

        return pages;
    }

    private static IReadOnlyList<string> Wrap(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [""];
        }

        var result = new List<string>();
        var paragraphs = text.Replace("\r\n", "\n").Split('\n');
        foreach (var paragraph in paragraphs)
        {
            if (paragraph.Length <= maxChars)
            {
                result.Add(paragraph);
                continue;
            }

            var words = paragraph.Split(' ');
            var line = new StringBuilder();
            foreach (var word in words)
            {
                if (line.Length > 0 && line.Length + 1 + word.Length > maxChars)
                {
                    result.Add(line.ToString());
                    line.Clear();
                }

                if (line.Length > 0)
                {
                    line.Append(' ');
                }

                line.Append(word);
            }

            if (line.Length > 0)
            {
                result.Add(line.ToString());
            }
        }

        return result;
    }

    private static string EscapePdfString(string input)
    {
        var sb = new StringBuilder(input.Length + 8);
        foreach (var ch in input)
        {
            if (ch == '\\' || ch == '(' || ch == ')')
            {
                sb.Append('\\').Append(ch);
            }
            else if (ch >= 32 && ch <= 255)
            {
                sb.Append(ch);
            }
            else if (ch is '\u2013' or '\u2014')
            {
                sb.Append('-');
            }
            else if (ch is '\u2018' or '\u2019')
            {
                sb.Append('\'');
            }
            else if (ch is '\u201C' or '\u201D')
            {
                sb.Append('"');
            }
            else if (ch == '\u2022')
            {
                sb.Append('*');
            }
            else
            {
                sb.Append(' ');
            }
        }

        return sb.ToString();
    }
}
