using System.Text.RegularExpressions;

namespace WSR.Core.Storage;

public sealed record SlashCommandDefinition(
    string Trigger,
    string Label,
    string Description,
    Func<double?, DateTimeOffset, string> Expand);

public sealed record NoteTimestampAnchor(
    double TimestampSeconds,
    string DisplayLabel,
    string ContextLine);

public sealed record NoteCheckboxItem(
    int LineIndex,
    string Text,
    bool IsCompleted);

/// <summary>
/// Pure Markdown note-taking helpers powering Slash Commands (/todo, /decision,
/// /time, /h2, /callout, /table, /date), clickable audio timestamp anchors
/// ([MM:SS] / [HH:MM:SS]), and interactive inline checklist toggling.
/// </summary>
public static class NoteMarkdownHelper
{
    public const string AllFoldersFilter = "All Folders";

    public static IReadOnlyList<string> DefaultFolders { get; } =
    [
        "Inbox",
        "Work",
        "Clients",
        "1-on-1",
        "Personal"
    ];

    private static readonly Regex TimestampAnchorRegex = new(
        @"\[(?<ts>(?:\d{1,2}:)?\d{1,2}:\d{2})\]",
        RegexOptions.Compiled);

    private static readonly Regex CheckboxLineRegex = new(
        @"^(?<indent>\s*[-*]\s*)\[(?<state>[ xX])\]\s+(?<text>.+)$",
        RegexOptions.Compiled);

    public static IReadOnlyList<SlashCommandDefinition> Commands { get; } =
    [
        new("/todo", "To-Do Checkbox", "Insert an interactive - [ ] task", (_, _) => "- [ ] "),
        new("/done", "Completed Task", "Insert a checked - [x] task", (_, _) => "- [x] "),
        new("/decision", "Decision Callout", "Highlight a key meeting decision", (_, _) => "> **Decision:** "),
        new("/time", "Audio Timestamp", "Insert clickable [MM:SS] audio jump anchor", (sec, _) => FormatTimestampChip(sec ?? 0) + " "),
        new("/h1", "Heading 1", "Insert a large section heading", (_, _) => "# "),
        new("/h2", "Heading 2", "Insert a section heading", (_, _) => "## "),
        new("/h3", "Heading 3", "Insert a subsection heading", (_, _) => "### "),
        new("/callout", "Callout Note", "Insert a highlighted callout block", (_, _) => "> **Note:** "),
        new("/date", "Today's Date", "Insert current date (yyyy-MM-dd)", (_, now) => now.ToString("yyyy-MM-dd") + " "),
        new("/table", "Markdown Table", "Insert a 2-column summary table", (_, _) => "| Topic | Owner |\n| --- | --- |\n|  |  |\n"),
        new("/divider", "Divider", "Insert horizontal section rule", (_, _) => "\n---\n")
    ];

    public static string FormatTimestampChip(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return ts.TotalHours >= 1
            ? $"[{ts:hh\\:mm\\:ss}]"
            : $"[{ts:mm\\:ss}]";
    }

    public static bool TryExpandTrailingSlashCommand(
        string text,
        int caretIndex,
        double? audioSeconds,
        DateTimeOffset? now,
        out string updatedText,
        out int newCaretIndex)
    {
        updatedText = text ?? "";
        newCaretIndex = caretIndex;
        if (string.IsNullOrEmpty(updatedText) || caretIndex <= 0 || caretIndex > updatedText.Length)
        {
            return false;
        }

        var prefix = updatedText[..caretIndex];
        var slashIndex = prefix.LastIndexOf('/');
        if (slashIndex < 0)
        {
            return false;
        }

        // Only trigger when '/' is at the start of text or immediately preceded by whitespace.
        if (slashIndex > 0 && !char.IsWhiteSpace(prefix[slashIndex - 1]))
        {
            return false;
        }

        var token = prefix[slashIndex..];
        var cmd = Commands.FirstOrDefault(c => string.Equals(c.Trigger, token, StringComparison.OrdinalIgnoreCase));
        if (cmd is null)
        {
            return false;
        }

        var insertion = cmd.Expand(audioSeconds, now ?? DateTimeOffset.Now);
        updatedText = updatedText[..slashIndex] + insertion + updatedText[caretIndex..];
        newCaretIndex = slashIndex + insertion.Length;
        return true;
    }

    public static IReadOnlyList<NoteTimestampAnchor> ExtractTimestampAnchors(string? notes)
    {
        if (string.IsNullOrWhiteSpace(notes))
        {
            return [];
        }

        var results = new List<NoteTimestampAnchor>();
        var lines = notes.Replace("\r\n", "\n").Split('\n');
        foreach (var rawLine in lines)
        {
            foreach (Match match in TimestampAnchorRegex.Matches(rawLine))
            {
                if (!TryParseSeconds(match.Groups["ts"].Value, out var seconds))
                {
                    continue;
                }

                var context = rawLine.Replace(match.Value, "").Trim(' ', '-', '*', '>');
                if (context.Length > 48)
                {
                    context = context[..48].TrimEnd() + "…";
                }

                results.Add(new NoteTimestampAnchor(
                    seconds,
                    match.Value,
                    string.IsNullOrWhiteSpace(context) ? "Jump to audio" : context));
            }
        }

        return results;
    }

    public static IReadOnlyList<NoteCheckboxItem> ExtractCheckboxes(string? notes)
    {
        if (string.IsNullOrWhiteSpace(notes))
        {
            return [];
        }

        var items = new List<NoteCheckboxItem>();
        var lines = notes.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var match = CheckboxLineRegex.Match(lines[i]);
            if (match.Success)
            {
                var isDone = match.Groups["state"].Value.Equals("x", StringComparison.OrdinalIgnoreCase);
                items.Add(new NoteCheckboxItem(i, match.Groups["text"].Value.Trim(), isDone));
            }
        }

        return items;
    }

    public static string ToggleCheckboxAtLine(string? notes, int lineIndex, bool completed)
    {
        if (string.IsNullOrEmpty(notes) || lineIndex < 0)
        {
            return notes ?? "";
        }

        var lineBreak = notes.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = notes.Replace("\r\n", "\n").Split('\n');
        if (lineIndex >= lines.Length)
        {
            return notes;
        }

        var match = CheckboxLineRegex.Match(lines[lineIndex]);
        if (!match.Success)
        {
            return notes;
        }

        var mark = completed ? "x" : " ";
        lines[lineIndex] = $"{match.Groups["indent"].Value}[{mark}] {match.Groups["text"].Value}";
        return string.Join(lineBreak, lines);
    }

    private static bool TryParseSeconds(string value, out double seconds)
    {
        seconds = 0;
        var parts = value.Split(':');
        if (parts.Length == 2 && int.TryParse(parts[0], out var m) && int.TryParse(parts[1], out var s))
        {
            seconds = (m * 60) + s;
            return true;
        }

        if (parts.Length == 3 && int.TryParse(parts[0], out var h) && int.TryParse(parts[1], out var m3) && int.TryParse(parts[2], out var s3))
        {
            seconds = (h * 3600) + (m3 * 60) + s3;
            return true;
        }

        return false;
    }
}
