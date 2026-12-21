using System.Text.RegularExpressions;
using WSR.Core.Models;

namespace WSR.Core.Storage;

/// <summary>
/// Atomically renames a speaker label across structured transcript segments and
/// canonical transcript text so edits stay consistent across UI and exports.
/// </summary>
public static class SpeakerRenamer
{
    public static (string UpdatedTranscript, List<TranscriptSegment> UpdatedSegments, int ReplacedSegmentCount) Rename(
        string transcriptText,
        IReadOnlyList<TranscriptSegment> segments,
        string oldSpeaker,
        string newSpeaker)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var from = oldSpeaker?.Trim() ?? "";
        var to = newSpeaker?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(from))
        {
            throw new ArgumentException("The current speaker name is required.", nameof(oldSpeaker));
        }

        if (string.IsNullOrWhiteSpace(to))
        {
            throw new ArgumentException("The new speaker name is required.", nameof(newSpeaker));
        }

        var replaced = 0;
        var updatedSegments = new List<TranscriptSegment>(segments.Count);
        foreach (var segment in segments)
        {
            var isMatch = string.Equals(segment.Speaker?.Trim(), from, StringComparison.OrdinalIgnoreCase);
            if (isMatch)
            {
                replaced++;
            }

            updatedSegments.Add(new TranscriptSegment
            {
                Id = segment.Id,
                Speaker = isMatch ? to : segment.Speaker ?? "",
                StartTime = segment.StartTime,
                EndTime = segment.EndTime,
                Text = segment.Text
            });
        }

        var updatedText = transcriptText ?? "";
        if (!string.IsNullOrWhiteSpace(updatedText))
        {
            // Match speaker headings at line starts (e.g. "Speaker 1:" or "Speaker 1: hello")
            var pattern = $@"(?m)^(?<indent>[ \t]*){Regex.Escape(from)}(?<colon>\s*:)";
            updatedText = Regex.Replace(
                updatedText,
                pattern,
                match => $"{match.Groups["indent"].Value}{to}{match.Groups["colon"].Value}",
                RegexOptions.IgnoreCase);
        }

        return (updatedText, updatedSegments, replaced);
    }

    public static string RenameInSummary(string summaryText, string oldSpeaker, string newSpeaker)
    {
        if (string.IsNullOrWhiteSpace(summaryText) ||
            string.IsNullOrWhiteSpace(oldSpeaker) ||
            string.IsNullOrWhiteSpace(newSpeaker))
        {
            return summaryText ?? "";
        }

        var from = oldSpeaker.Trim();
        var to = newSpeaker.Trim();
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            return summaryText;
        }

        var pattern = $@"(?<![A-Za-z0-9_]){Regex.Escape(from)}(?![A-Za-z0-9_])";
        return Regex.Replace(summaryText, pattern, _ => to, RegexOptions.IgnoreCase);
    }
}
