using System.Globalization;
using System.Text;
using WinPic.Core.Models;

namespace WinPic.AI.Calendar;

/// <summary>
/// Pure C# RFC 5545 iCalendar (.ics) parser supporting line unfolding, VEVENT extraction,
/// UTC / local / all-day timestamps, and yearly RRULE expansion for birthdays &amp; anniversaries.
/// </summary>
public static class IcsCalendarParser
{
    public static IReadOnlyList<CalendarEventItem> Parse(string icsText, string calendarName = "Calendar")
    {
        if (string.IsNullOrWhiteSpace(icsText)) return [];

        var unfoldedLines = UnfoldLines(icsText);
        var events = new List<CalendarEventItem>();

        bool inEvent = false;
        string uid = string.Empty;
        string summary = string.Empty;
        string location = string.Empty;
        string rrule = string.Empty;
        DateTimeOffset? dtStart = null;
        DateTimeOffset? dtEnd = null;
        bool isAllDay = false;

        foreach (var line in unfoldedLines)
        {
            if (line.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                inEvent = true;
                uid = string.Empty;
                summary = string.Empty;
                location = string.Empty;
                rrule = string.Empty;
                dtStart = null;
                dtEnd = null;
                isAllDay = false;
                continue;
            }

            if (line.Equals("END:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                if (inEvent && !string.IsNullOrWhiteSpace(summary) && dtStart.HasValue)
                {
                    var effectiveEnd = dtEnd ?? (isAllDay ? dtStart.Value.AddDays(1) : dtStart.Value.AddHours(1));
                    if (effectiveEnd < dtStart.Value) effectiveEnd = dtStart.Value.AddHours(1);

                    var baseUid = string.IsNullOrWhiteSpace(uid)
                        ? $"{calendarName}:{summary}:{dtStart.Value.UtcTicks}"
                        : uid;

                    events.Add(new CalendarEventItem(
                        baseUid,
                        calendarName,
                        summary,
                        location,
                        dtStart.Value.UtcTicks,
                        effectiveEnd.UtcTicks,
                        isAllDay));

                    // Expand simple yearly recurring events (birthdays/anniversaries) into recent & current years
                    if (rrule.Contains("FREQ=YEARLY", StringComparison.OrdinalIgnoreCase))
                    {
                        var duration = effectiveEnd - dtStart.Value;
                        var nowYear = DateTime.UtcNow.Year;
                        for (var yr = nowYear - 2; yr <= nowYear + 1; yr++)
                        {
                            if (yr == dtStart.Value.Year) continue;
                            try
                            {
                                var day = Math.Min(dtStart.Value.Day, DateTime.DaysInMonth(yr, dtStart.Value.Month));
                                var occStart = new DateTimeOffset(yr, dtStart.Value.Month, day,
                                    dtStart.Value.Hour, dtStart.Value.Minute, dtStart.Value.Second, dtStart.Value.Offset);
                                var occEnd = occStart + duration;
                                events.Add(new CalendarEventItem(
                                    $"{baseUid}#{yr}",
                                    calendarName,
                                    summary,
                                    location,
                                    occStart.UtcTicks,
                                    occEnd.UtcTicks,
                                    isAllDay));
                            }
                            catch { }
                        }
                    }
                }

                inEvent = false;
                continue;
            }

            if (!inEvent) continue;

            var colonIdx = line.IndexOf(':');
            if (colonIdx <= 0) continue;

            var propAndParams = line[..colonIdx];
            var rawValue = line[(colonIdx + 1)..];
            var semiIdx = propAndParams.IndexOf(';');
            var propName = semiIdx > 0 ? propAndParams[..semiIdx] : propAndParams;
            var propParams = semiIdx > 0 ? propAndParams[(semiIdx + 1)..] : string.Empty;

            switch (propName.ToUpperInvariant())
            {
                case "UID":
                    uid = rawValue.Trim();
                    break;
                case "SUMMARY":
                    summary = UnescapeIcsText(rawValue);
                    break;
                case "LOCATION":
                    location = UnescapeIcsText(rawValue);
                    break;
                case "RRULE":
                    rrule = rawValue.Trim();
                    break;
                case "DTSTART":
                    if (TryParseIcsDate(rawValue, propParams, out var parsedStart, out var startAllDay))
                    {
                        dtStart = parsedStart;
                        isAllDay = startAllDay;
                    }
                    break;
                case "DTEND":
                    if (TryParseIcsDate(rawValue, propParams, out var parsedEnd, out _))
                    {
                        dtEnd = parsedEnd;
                    }
                    break;
            }
        }

        return events;
    }

    private static List<string> UnfoldLines(string text)
    {
        var rawLines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var unfolded = new List<string>(rawLines.Length);
        var current = new StringBuilder();

        foreach (var line in rawLines)
        {
            if (line.Length > 0 && (line[0] == ' ' || line[0] == '\t'))
            {
                current.Append(line.AsSpan(1));
            }
            else
            {
                if (current.Length > 0)
                {
                    unfolded.Add(current.ToString());
                    current.Clear();
                }
                current.Append(line);
            }
        }

        if (current.Length > 0)
        {
            unfolded.Add(current.ToString());
        }

        return unfolded;
    }

    private static bool TryParseIcsDate(string rawValue, string propParams, out DateTimeOffset result, out bool isAllDay)
    {
        result = default;
        isAllDay = false;
        var val = rawValue.Trim();
        if (val.Length < 8) return false;

        // All-day date: YYYYMMDD
        if (val.Length == 8 || propParams.Contains("VALUE=DATE", StringComparison.OrdinalIgnoreCase))
        {
            if (DateTime.TryParseExact(val[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            {
                result = new DateTimeOffset(d, TimeZoneInfo.Local.GetUtcOffset(d));
                isAllDay = true;
                return true;
            }
            return false;
        }

        // UTC timestamp: YYYYMMDDTHHMMSSZ
        if (val.EndsWith('Z') &&
            DateTime.TryParseExact(val, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc))
        {
            result = new DateTimeOffset(utc, TimeSpan.Zero);
            return true;
        }

        // Floating / TZID local timestamp: YYYYMMDDTHHMMSS
        if (DateTime.TryParseExact(val, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            result = new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
            return true;
        }

        return false;
    }

    private static string UnescapeIcsText(string text)
    {
        return text
            .Replace("\\n", " ", StringComparison.OrdinalIgnoreCase)
            .Replace("\\,", ",")
            .Replace("\\;", ";")
            .Replace("\\\\", "\\")
            .Trim();
    }
}
