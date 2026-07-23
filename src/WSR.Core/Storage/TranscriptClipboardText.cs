namespace WSR.Core.Storage;

/// <summary>
/// Creates a readable, provider-neutral clipboard document from the local
/// transcript and summary. Section headings are supplied by the presentation
/// layer so the combined text follows the selected UI language.
/// </summary>
public static class TranscriptClipboardText
{
    public static string Compose(
        string transcriptHeading,
        string? transcript,
        string summaryHeading,
        string? summary)
    {
        var sections = new List<string>(capacity: 2);
        AddSection(sections, transcriptHeading, transcript);
        AddSection(sections, summaryHeading, summary);
        return string.Join(Environment.NewLine + Environment.NewLine, sections);
    }

    private static void AddSection(List<string> sections, string heading, string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return;
        }

        var normalizedHeading = heading?.Trim();
        sections.Add(string.IsNullOrWhiteSpace(normalizedHeading)
            ? content.Trim()
            : $"{normalizedHeading}{Environment.NewLine}{content.Trim()}");
    }
}
