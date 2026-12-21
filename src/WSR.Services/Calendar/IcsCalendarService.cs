using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace WSR.Services.Calendar;

public sealed record CalendarMeetingEvent(
    string Summary,
    DateTimeOffset Start,
    DateTimeOffset End,
    IReadOnlyList<string> Attendees,
    string? Location = null);

/// <summary>
/// Lightweight read-only RFC 5545 (.ics) calendar reader supporting both local
/// .ics files and HTTPS/webcal subscription URLs (Google Calendar, Outlook, Apple iCloud).
/// Used to auto-fill active meeting titles and participant speaker hints when recording starts.
/// </summary>
public sealed class IcsCalendarService
{
    private readonly HttpClient httpClient;
    private readonly Func<bool> isLocalOnlyMode;
    private readonly object cacheGate = new();
    private string? cachedSource;
    private DateTimeOffset cachedAt;
    private IReadOnlyList<CalendarMeetingEvent> cachedEvents = [];

    public IcsCalendarService(HttpClient? httpClient = null, Func<bool>? isLocalOnlyMode = null)
    {
        this.httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        this.isLocalOnlyMode = isLocalOnlyMode ?? (() => false);
    }

    public async Task<IReadOnlyList<CalendarMeetingEvent>> LoadEventsAsync(
        string? source,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var trimmed = source?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return [];
        }

        lock (cacheGate)
        {
            if (!forceRefresh &&
                string.Equals(cachedSource, trimmed, StringComparison.OrdinalIgnoreCase) &&
                DateTimeOffset.UtcNow - cachedAt < TimeSpan.FromMinutes(5))
            {
                return cachedEvents;
            }
        }

        string icsText;
        if (File.Exists(trimmed))
        {
            icsText = await File.ReadAllTextAsync(trimmed, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var normalizedUrl = trimmed.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase)
                ? "https://" + trimmed["webcal://".Length..]
                : trimmed;

            if (!Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new InvalidOperationException("Calendar source must be a local .ics file path or an http(s)/webcal URL.");
            }

            if (isLocalOnlyMode() && !uri.IsLoopback)
            {
                throw new InvalidOperationException("Local-Only Mode is active. Use a local .ics file or disable Local-Only Mode to sync remote calendar URLs.");
            }

            using var response = await httpClient.GetAsync(uri, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            icsText = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }

        var events = ParseEvents(icsText);
        lock (cacheGate)
        {
            cachedSource = trimmed;
            cachedAt = DateTimeOffset.UtcNow;
            cachedEvents = events;
        }

        return events;
    }

    public async Task<CalendarMeetingEvent?> FindActiveOrUpcomingEventAsync(
        string? source,
        DateTimeOffset? now = null,
        int leadWindowMinutes = 10,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return null;
        }

        var events = await LoadEventsAsync(source, forceRefresh: false, cancellationToken).ConfigureAwait(false);
        return SelectActiveOrUpcoming(events, now ?? DateTimeOffset.Now, leadWindowMinutes);
    }

    public static CalendarMeetingEvent? SelectActiveOrUpcoming(
        IReadOnlyList<CalendarMeetingEvent> events,
        DateTimeOffset now,
        int leadWindowMinutes = 10)
    {
        if (events is null || events.Count == 0)
        {
            return null;
        }

        var lead = TimeSpan.FromMinutes(Math.Max(0, leadWindowMinutes));
        // Prefer currently active event first, then imminent upcoming event within lead window.
        var active = events
            .Where(e => e.Start <= now && e.End >= now)
            .OrderByDescending(e => e.Start)
            .FirstOrDefault();
        if (active is not null)
        {
            return active;
        }

        return events
            .Where(e => e.Start > now && e.Start <= now + lead)
            .OrderBy(e => e.Start)
            .FirstOrDefault();
    }

    public static IReadOnlyList<CalendarMeetingEvent> ParseEvents(string icsContent)
    {
        if (string.IsNullOrWhiteSpace(icsContent))
        {
            return [];
        }

        var unfoldedLines = UnfoldLines(icsContent);
        var events = new List<CalendarMeetingEvent>();
        var inEvent = false;
        string? summary = null;
        string? location = null;
        DateTimeOffset? dtStart = null;
        DateTimeOffset? dtEnd = null;
        var attendees = new List<string>();

        foreach (var rawLine in unfoldedLines)
        {
            var line = rawLine.TrimEnd('\r', '\n');
            if (line.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                inEvent = true;
                summary = null;
                location = null;
                dtStart = null;
                dtEnd = null;
                attendees.Clear();
                continue;
            }

            if (line.Equals("END:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                if (inEvent && !string.IsNullOrWhiteSpace(summary) && dtStart.HasValue)
                {
                    var end = dtEnd.HasValue && dtEnd.Value >= dtStart.Value
                        ? dtEnd.Value
                        : dtStart.Value.AddHours(1);
                    events.Add(new CalendarMeetingEvent(
                        UnescapeIcsText(summary),
                        dtStart.Value,
                        end,
                        attendees.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                        string.IsNullOrWhiteSpace(location) ? null : UnescapeIcsText(location)));
                }

                inEvent = false;
                continue;
            }

            if (!inEvent)
            {
                continue;
            }

            var colonIndex = line.IndexOf(':');
            if (colonIndex <= 0)
            {
                continue;
            }

            var header = line[..colonIndex];
            var value = line[(colonIndex + 1)..];
            var propName = header.Split(';')[0].Trim().ToUpperInvariant();

            switch (propName)
            {
                case "SUMMARY":
                    summary = value.Trim();
                    break;
                case "LOCATION":
                    location = value.Trim();
                    break;
                case "DTSTART":
                    if (TryParseIcsDateTime(value.Trim(), header, out var parsedStart))
                    {
                        dtStart = parsedStart;
                    }
                    break;
                case "DTEND":
                    if (TryParseIcsDateTime(value.Trim(), header, out var parsedEnd))
                    {
                        dtEnd = parsedEnd;
                    }
                    break;
                case "ATTENDEE":
                    var attendee = ParseAttendeeDisplayName(header, value);
                    if (!string.IsNullOrWhiteSpace(attendee))
                    {
                        attendees.Add(attendee);
                    }
                    break;
            }
        }

        return events.OrderBy(e => e.Start).ToList();
    }

    private static List<string> UnfoldLines(string content)
    {
        var raw = content.Replace("\r\n", "\n").Split('\n');
        var result = new List<string>(raw.Length);
        foreach (var line in raw)
        {
            if (line.Length > 0 && (line[0] == ' ' || line[0] == '\t') && result.Count > 0)
            {
                result[^1] += line[1..];
            }
            else
            {
                result.Add(line);
            }
        }

        return result;
    }

    private static bool TryParseIcsDateTime(string value, string header, out DateTimeOffset result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (value.EndsWith('Z') &&
            DateTime.TryParseExact(
                value,
                "yyyyMMdd'T'HHmmss'Z'",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var utcDt))
        {
            result = new DateTimeOffset(utcDt, TimeSpan.Zero).ToLocalTime();
            return true;
        }

        if (DateTime.TryParseExact(
                value,
                ["yyyyMMdd'T'HHmmss", "yyyyMMdd"],
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var localDt))
        {
            var tzMatch = Regex.Match(header, @"TZID=([^;:]+)", RegexOptions.IgnoreCase);
            if (tzMatch.Success)
            {
                var tzId = tzMatch.Groups[1].Value.Trim('"');
                if (TryFindTimeZone(tzId, out var tz))
                {
                    var offset = tz.GetUtcOffset(localDt);
                    result = new DateTimeOffset(localDt, offset).ToLocalTime();
                    return true;
                }
            }

            result = new DateTimeOffset(DateTime.SpecifyKind(localDt, DateTimeKind.Local));
            return true;
        }

        return false;
    }

    private static bool TryFindTimeZone(string tzId, out TimeZoneInfo tz)
    {
        try
        {
            tz = TimeZoneInfo.FindSystemTimeZoneById(tzId);
            return true;
        }
        catch
        {
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(tzId, out var windowsId))
            {
                try
                {
                    tz = TimeZoneInfo.FindSystemTimeZoneById(windowsId);
                    return true;
                }
                catch
                {
                }
            }

            tz = TimeZoneInfo.Local;
            return false;
        }
    }

    private static string? ParseAttendeeDisplayName(string header, string value)
    {
        var cnMatch = Regex.Match(header, @"CN=(?:""(?<q>[^""]+)""|(?<u>[^;:]+))", RegexOptions.IgnoreCase);
        if (cnMatch.Success)
        {
            var cn = cnMatch.Groups["q"].Success ? cnMatch.Groups["q"].Value : cnMatch.Groups["u"].Value;
            cn = cn.Trim();
            if (!string.IsNullOrWhiteSpace(cn) && !cn.Contains('@'))
            {
                return UnescapeIcsText(cn);
            }
        }

        var mailto = value.Trim();
        if (mailto.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            mailto = mailto["mailto:".Length..].Trim();
        }

        var at = mailto.IndexOf('@');
        if (at > 0)
        {
            var localPart = mailto[..at].Replace('.', ' ').Replace('_', ' ').Trim();
            if (!string.IsNullOrWhiteSpace(localPart))
            {
                return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(localPart.ToLowerInvariant());
            }
        }

        return null;
    }

    private static string UnescapeIcsText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        return new StringBuilder(text)
            .Replace(@"\n", " ")
            .Replace(@"\N", " ")
            .Replace(@"\,", ",")
            .Replace(@"\;", ";")
            .Replace(@"\\", @"\")
            .ToString()
            .Trim();
    }
}
