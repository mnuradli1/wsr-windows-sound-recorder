using System.Text.RegularExpressions;
using WSR.Core.Models;

namespace WSR.Core.Storage;

public sealed record PreviousMeetingContext(
    Guid PreviousRecordingId,
    string PreviousTitle,
    DateTimeOffset PreviousStartedAt,
    IReadOnlyList<string> OpenActionItems);

public sealed record PersonMeetingRef(
    Guid RecordingId,
    string DisplayName,
    DateTimeOffset StartedAt,
    int OpenActionItemsCount);

public sealed record PersonDirectoryEntry(
    string Name,
    int MeetingCount,
    int OpenActionItemsCount,
    IReadOnlyList<PersonMeetingRef> Meetings);

/// <summary>
/// Powers "Last Time We Met" recurring-meeting memory and the cross-meeting
/// People Directory (aggregating speakers, calendar attendees, and open tasks).
/// </summary>
public static class PeopleAndSeriesTracker
{
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "meeting", "recording", "note", "notes", "daily", "sync", "call", "chat", "review", "the", "and", "for", "with", "dan", "rapat"
    };

    public static PreviousMeetingContext? FindPreviousMeetingContext(
        RecordingItem current,
        IReadOnlyList<RecordingItem> allItems)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (allItems is null || allItems.Count <= 1)
        {
            return null;
        }

        var currentKeywords = ExtractSeriesKeywords(current.DisplayName);
        var currentTags = (current.Metadata.Tags ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var candidates = allItems
            .Where(item => item.Id != current.Id && item.StartedAt < current.StartedAt)
            .Select(item => new
            {
                Item = item,
                Score = ScoreSeriesSimilarity(current, currentKeywords, currentTags, item)
            })
            .Where(x => x.Score >= 2)
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Item.StartedAt)
            .ToList();

        var previous = candidates.FirstOrDefault()?.Item;
        if (previous is null)
        {
            return null;
        }

        var openTasks = new List<string>();
        if (File.Exists(previous.SummaryPath))
        {
            try
            {
                var summary = File.ReadAllText(previous.SummaryPath);
                openTasks.AddRange(
                    ActionItemsTracker.ParseFromSummary(previous, summary)
                        .Where(a => !a.IsCompleted)
                        .Select(a => a.Text));
            }
            catch
            {
            }
        }

        foreach (var cb in NoteMarkdownHelper.ExtractCheckboxes(previous.Metadata.ManualNotes).Where(c => !c.IsCompleted))
        {
            if (!openTasks.Contains(cb.Text, StringComparer.OrdinalIgnoreCase))
            {
                openTasks.Add(cb.Text);
            }
        }

        return new PreviousMeetingContext(
            previous.Id,
            previous.DisplayName,
            previous.StartedAt,
            openTasks.Take(8).ToList());
    }

    public static IReadOnlyList<PersonDirectoryEntry> BuildPeopleDirectory(
        IReadOnlyList<RecordingItem> allItems,
        RecordingLibrary library)
    {
        ArgumentNullException.ThrowIfNull(allItems);
        ArgumentNullException.ThrowIfNull(library);

        var map = new Dictionary<string, List<PersonMeetingRef>>(StringComparer.OrdinalIgnoreCase);
        var canonicalNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in allItems.OrderByDescending(r => r.StartedAt))
        {
            var people = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Speakers from transcript segments
            if (item.HasTranscriptSegments)
            {
                try
                {
                    foreach (var seg in library.LoadTranscriptSegments(item))
                    {
                        var spk = seg.Speaker?.Trim();
                        if (!string.IsNullOrWhiteSpace(spk))
                        {
                            people.Add(spk);
                        }
                    }
                }
                catch
                {
                }
            }

            // 2. Calendar attendees recorded in bookmarks ("Attendees: Alice, Bob")
            if (item.Metadata.Bookmarks is { Count: > 0 })
            {
                foreach (var bm in item.Metadata.Bookmarks)
                {
                    if (bm.Label.StartsWith("Attendees:", StringComparison.OrdinalIgnoreCase))
                    {
                        var raw = bm.Label["Attendees:".Length..];
                        foreach (var attendee in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            if (!string.IsNullOrWhiteSpace(attendee))
                            {
                                people.Add(attendee);
                            }
                        }
                    }
                }
            }

            if (people.Count == 0)
            {
                continue;
            }

            var openTasks = 0;
            if (File.Exists(item.SummaryPath))
            {
                try
                {
                    openTasks = ActionItemsTracker
                        .ParseFromSummary(item, File.ReadAllText(item.SummaryPath))
                        .Count(a => !a.IsCompleted);
                }
                catch
                {
                }
            }

            openTasks += NoteMarkdownHelper.ExtractCheckboxes(item.Metadata.ManualNotes).Count(c => !c.IsCompleted);

            foreach (var person in people)
            {
                canonicalNames.TryAdd(person, person);
                if (!map.TryGetValue(person, out var list))
                {
                    list = [];
                    map[person] = list;
                }

                list.Add(new PersonMeetingRef(item.Id, item.DisplayName, item.StartedAt, openTasks));
            }
        }

        return map
            .Select(kvp => new PersonDirectoryEntry(
                canonicalNames[kvp.Key],
                kvp.Value.Count,
                kvp.Value.Sum(m => m.OpenActionItemsCount),
                kvp.Value))
            .OrderByDescending(p => p.MeetingCount)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static int ScoreSeriesSimilarity(
        RecordingItem current,
        HashSet<string> currentKeywords,
        HashSet<string> currentTags,
        RecordingItem candidate)
    {
        var score = 0;
        var candidateKeywords = ExtractSeriesKeywords(candidate.DisplayName);
        var sharedKeywords = currentKeywords.Intersect(candidateKeywords, StringComparer.OrdinalIgnoreCase).Count();
        score += sharedKeywords * 2;

        if (current.HasFolder && string.Equals(current.FolderName, candidate.FolderName, StringComparison.OrdinalIgnoreCase))
        {
            score += 1;
        }

        if (candidate.Metadata.Tags is { Count: > 0 } && currentTags.Count > 0)
        {
            var sharedTags = candidate.Metadata.Tags.Count(t => currentTags.Contains(t));
            score += sharedTags * 2;
        }

        return score;
    }

    private static HashSet<string> ExtractSeriesKeywords(string title)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(title))
        {
            return set;
        }

        foreach (Match match in Regex.Matches(title, @"[\p{L}]{3,}"))
        {
            var word = match.Value;
            if (!StopWords.Contains(word))
            {
                set.Add(word);
            }
        }

        return set;
    }
}
