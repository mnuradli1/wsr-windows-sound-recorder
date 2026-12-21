using System.Text;
using System.Text.RegularExpressions;
using WSR.Core.Models;

namespace WSR.Core.Storage;

public sealed record ActionItemEntry(
    Guid RecordingId,
    string RecordingDisplayName,
    DateTimeOffset RecordedAt,
    string SummaryPath,
    int LineIndex,
    string Text,
    bool IsCompleted);

/// <summary>
/// Extracts and persists checkable Action Items across every meeting summary in
/// a recording library. Toggling an item updates the underlying .summary.md file
/// atomically (converting plain "- Do X" bullets into "- [x] Do X" / "- [ ] Do X").
/// </summary>
public static partial class ActionItemsTracker
{
    private static readonly Regex CheckboxBulletRegex = CheckboxBulletPattern();
    private static readonly Regex PlainBulletRegex = PlainBulletPattern();

    public static IReadOnlyList<ActionItemEntry> LoadAll(IReadOnlyList<RecordingItem> recordings)
    {
        ArgumentNullException.ThrowIfNull(recordings);
        var results = new List<ActionItemEntry>();

        foreach (var recording in recordings.OrderByDescending(r => r.StartedAt))
        {
            if (!File.Exists(recording.SummaryPath))
            {
                continue;
            }

            string[] lines;
            try
            {
                lines = File.ReadAllLines(recording.SummaryPath, Encoding.UTF8);
            }
            catch
            {
                continue;
            }

            results.AddRange(ParseLines(recording, lines));
        }

        return results;
    }

    public static IReadOnlyList<ActionItemEntry> ParseFromSummary(RecordingItem recording, string? summaryMarkdown)
    {
        ArgumentNullException.ThrowIfNull(recording);
        if (string.IsNullOrWhiteSpace(summaryMarkdown))
        {
            return [];
        }

        var lines = summaryMarkdown.Replace("\r\n", "\n").Split('\n');
        return ParseLines(recording, lines);
    }

    private static List<ActionItemEntry> ParseLines(RecordingItem recording, string[] lines)
    {
        var results = new List<ActionItemEntry>();
        var inActionSection = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            var trimmed = raw.Trim();

            if (trimmed.StartsWith('#'))
            {
                inActionSection = trimmed.Contains("action item", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Contains("next step", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Contains("tindak lanjut", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            var checkboxMatch = CheckboxBulletRegex.Match(raw);
            if (checkboxMatch.Success)
            {
                var isDone = checkboxMatch.Groups["state"].Value.Equals("x", StringComparison.OrdinalIgnoreCase);
                var text = checkboxMatch.Groups["text"].Value.Trim();
                if (!IsNonePlaceholder(text))
                {
                    results.Add(new ActionItemEntry(
                        recording.Id,
                        recording.DisplayName,
                        recording.StartedAt,
                        recording.SummaryPath,
                        i,
                        text,
                        isDone));
                }

                continue;
            }

            if (!inActionSection)
            {
                continue;
            }

            var plainMatch = PlainBulletRegex.Match(raw);
            if (plainMatch.Success)
            {
                var text = plainMatch.Groups["text"].Value.Trim();
                if (!IsNonePlaceholder(text))
                {
                    results.Add(new ActionItemEntry(
                        recording.Id,
                        recording.DisplayName,
                        recording.StartedAt,
                        recording.SummaryPath,
                        i,
                        text,
                        IsCompleted: false));
                }
            }
        }

        return results;
    }

    public static bool ToggleItem(ActionItemEntry entry, bool completed)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!File.Exists(entry.SummaryPath))
        {
            return false;
        }

        var lines = File.ReadAllLines(entry.SummaryPath, Encoding.UTF8);
        if (entry.LineIndex < 0 || entry.LineIndex >= lines.Length)
        {
            return false;
        }

        var original = lines[entry.LineIndex];
        var mark = completed ? "x" : " ";
        var checkboxMatch = CheckboxBulletRegex.Match(original);
        if (checkboxMatch.Success)
        {
            lines[entry.LineIndex] = $"{checkboxMatch.Groups["indent"].Value}- [{mark}] {checkboxMatch.Groups["text"].Value.Trim()}";
        }
        else
        {
            var plainMatch = PlainBulletRegex.Match(original);
            if (!plainMatch.Success)
            {
                return false;
            }

            lines[entry.LineIndex] = $"{plainMatch.Groups["indent"].Value}- [{mark}] {plainMatch.Groups["text"].Value.Trim()}";
        }

        var updated = string.Join(Environment.NewLine, lines);
        StorageFile.WriteAllText(entry.SummaryPath, updated);
        return true;
    }

    private static bool IsNonePlaceholder(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        var normalized = text.Trim().Trim('.', '-', '*').ToLowerInvariant();
        return normalized is "none" or "n/a" or "tidak ada" or "none.";
    }

    [GeneratedRegex(@"^(?<indent>\s*)[-*]\s*\[(?<state>[ xX])\]\s+(?<text>.+)$")]
    private static partial Regex CheckboxBulletPattern();

    [GeneratedRegex(@"^(?<indent>\s*)[-*]\s+(?<text>.+)$")]
    private static partial Regex PlainBulletPattern();
}
