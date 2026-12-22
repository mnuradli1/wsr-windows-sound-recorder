using System.Text.RegularExpressions;
using WSR.Core.Models;

namespace WSR.Core.Storage;

public sealed record LinkedNoteRef(
    Guid RecordingId,
    string DisplayName,
    bool IsBacklink);

/// <summary>
/// Parses Obsidian-style [[Wiki-Links]] across notes and summaries, resolving
/// both outgoing links and incoming Backlinks between meetings & standalone notes.
/// </summary>
public static class WikiLinkResolver
{
    private static readonly Regex WikiLinkRegex = new(
        @"\[\[(?<target>[^\]\|]+?)(?:\|[^\]]+)?\]\]",
        RegexOptions.Compiled);

    public static IReadOnlyList<string> ExtractLinkTargets(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var targets = new List<string>();
        foreach (Match match in WikiLinkRegex.Matches(text))
        {
            var target = match.Groups["target"].Value.Trim();
            if (!string.IsNullOrWhiteSpace(target) &&
                !targets.Contains(target, StringComparer.OrdinalIgnoreCase))
            {
                targets.Add(target);
            }
        }

        return targets;
    }

    public static IReadOnlyList<LinkedNoteRef> ResolveOutgoingLinks(
        RecordingItem source,
        IReadOnlyList<RecordingItem> allItems,
        string? summaryText = null,
        string? transcriptText = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (allItems is null || allItems.Count == 0)
        {
            return [];
        }

        var combined = $"{source.Metadata.ManualNotes}\n{summaryText}\n{transcriptText}";
        var targets = ExtractLinkTargets(combined);
        if (targets.Count == 0)
        {
            return [];
        }

        var links = new List<LinkedNoteRef>();
        foreach (var targetName in targets)
        {
            var matched = allItems.FirstOrDefault(item =>
                item.Id != source.Id &&
                (string.Equals(item.DisplayName, targetName, StringComparison.OrdinalIgnoreCase) ||
                 item.DisplayName.Contains(targetName, StringComparison.OrdinalIgnoreCase)));
            if (matched is not null && links.All(l => l.RecordingId != matched.Id))
            {
                links.Add(new LinkedNoteRef(matched.Id, matched.DisplayName, IsBacklink: false));
            }
        }

        return links;
    }

    public static IReadOnlyList<LinkedNoteRef> FindBacklinks(
        RecordingItem target,
        IReadOnlyList<RecordingItem> allItems,
        Func<RecordingItem, string>? summaryReader = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (allItems is null || allItems.Count == 0)
        {
            return [];
        }

        var results = new List<LinkedNoteRef>();
        foreach (var candidate in allItems)
        {
            if (candidate.Id == target.Id)
            {
                continue;
            }

            var summary = summaryReader is not null
                ? summaryReader(candidate)
                : (File.Exists(candidate.SummaryPath) ? SafeReadText(candidate.SummaryPath) : "");
            var linkNames = ExtractLinkTargets($"{candidate.Metadata.ManualNotes}\n{summary}");
            if (linkNames.Any(name =>
                    string.Equals(name, target.DisplayName, StringComparison.OrdinalIgnoreCase) ||
                    target.DisplayName.Contains(name, StringComparison.OrdinalIgnoreCase)))
            {
                results.Add(new LinkedNoteRef(candidate.Id, candidate.DisplayName, IsBacklink: true));
            }
        }

        return results;
    }

    private static string SafeReadText(string path)
    {
        try { return File.ReadAllText(path); }
        catch { return ""; }
    }
}
