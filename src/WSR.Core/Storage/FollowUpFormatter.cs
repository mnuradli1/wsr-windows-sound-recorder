using System.Text;
using System.Text.RegularExpressions;

namespace WSR.Core.Storage;

/// <summary>
/// Converts Markdown meeting summaries into clean WhatsApp/Slack chat recaps
/// and pre-filled mailto: follow-up email drafts.
/// </summary>
public static class FollowUpFormatter
{
    public static string FormatForChat(
        string title,
        DateTimeOffset startedAt,
        string summaryMarkdown,
        string? manualNotes = null)
    {
        var sb = new StringBuilder();
        var safeTitle = string.IsNullOrWhiteSpace(title) ? "Meeting Recap" : title.Trim();
        sb.AppendLine($"*{safeTitle}*");
        sb.AppendLine($"_{startedAt.LocalDateTime:dd MMM yyyy · HH:mm}_");
        sb.AppendLine();

        var body = (summaryMarkdown ?? "").Replace("\r\n", "\n").Trim();
        if (!string.IsNullOrWhiteSpace(body))
        {
            foreach (var rawLine in body.Split('\n'))
            {
                var line = rawLine.TrimEnd();
                if (string.IsNullOrWhiteSpace(line))
                {
                    sb.AppendLine();
                    continue;
                }

                if (Regex.IsMatch(line, @"^#{1,6}\s+"))
                {
                    var heading = Regex.Replace(line, @"^#{1,6}\s+", "").Trim();
                    sb.AppendLine($"*{heading}*");
                    continue;
                }

                var converted = Regex.Replace(line, @"\*\*(.+?)\*\*", "*$1*");
                if (converted.StartsWith("- [ ] ", StringComparison.Ordinal))
                {
                    converted = "☐ " + converted[6..];
                }
                else if (converted.StartsWith("- [x] ", StringComparison.OrdinalIgnoreCase))
                {
                    converted = "☑ " + converted[6..];
                }
                else if (converted.StartsWith("- ", StringComparison.Ordinal) || converted.StartsWith("* ", StringComparison.Ordinal))
                {
                    converted = "• " + converted[2..];
                }

                sb.AppendLine(converted);
            }
        }
        else if (!string.IsNullOrWhiteSpace(manualNotes))
        {
            sb.AppendLine("*Notes*");
            sb.AppendLine(manualNotes.Trim());
        }

        return sb.ToString().Trim();
    }

    public static string BuildMailtoUri(
        string title,
        DateTimeOffset startedAt,
        string summaryMarkdown,
        string? manualNotes = null)
    {
        var safeTitle = string.IsNullOrWhiteSpace(title) ? "Meeting Recap" : title.Trim();
        var subject = $"Meeting Recap: {safeTitle} ({startedAt.LocalDateTime:dd MMM yyyy})";
        var plainBody = FormatForChat(safeTitle, startedAt, summaryMarkdown, manualNotes)
            .Replace("*", "")
            .Replace("_", "");

        // Keep well within Windows ShellExecute / mailto URI length limits (~1800 chars encoded).
        if (plainBody.Length > 1200)
        {
            plainBody = plainBody[..1180].TrimEnd() + "\n\n...(truncated — full notes copied/exported from WSR)";
        }

        return $"mailto:?subject={Uri.EscapeDataString(subject)}&body={Uri.EscapeDataString(plainBody)}";
    }
}
