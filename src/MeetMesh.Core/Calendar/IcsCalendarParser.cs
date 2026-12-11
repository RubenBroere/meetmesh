using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using NodaTime;

namespace MeetMesh.Core.Calendar;

public sealed record ParsedIcsFeed(
    IReadOnlyList<Interval> BusyIntervals,
    int TotalEventsInFeed);

public static class IcsCalendarParser
{
    public static ParsedIcsFeed ParseBusyIntervals(
        string icsContent,
        Interval window,
        string fallbackTimeZoneId = "UTC")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(icsContent);

        var calendar = Ical.Net.Calendar.Load(icsContent)
            ?? throw new InvalidOperationException("Failed to parse iCalendar (.ics) content.");

        var totalEvents = calendar.Events.Count;
        var fallbackZone = DateTimeZoneProviders.Tzdb.GetZoneOrNull(fallbackTimeZoneId) ?? DateTimeZone.Utc;

        // Expand slightly around window to catch timezone/all-day boundary events
        var queryStart = new CalDateTime((window.Start - NodaTime.Duration.FromDays(1)).ToDateTimeUtc(), hasTime: true);
        var queryEnd = new CalDateTime((window.End + NodaTime.Duration.FromDays(1)).ToDateTimeUtc(), hasTime: true);

        var busyIntervals = new List<Interval>();
        var occurrences = calendar.GetOccurrences(queryStart).TakeWhileBefore(queryEnd);

        foreach (var occurrence in occurrences)
        {
            if (occurrence.Source is not CalendarEvent ev)
            {
                continue;
            }

            if (string.Equals(ev.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // RFC 5545 TRANSP:TRANSPARENT means "Free" (does not block busy time)
            if (string.Equals(ev.Transparency, "TRANSPARENT", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var startTime = occurrence.Period.StartTime;
            var endTime = occurrence.Period.EffectiveEndTime ?? startTime;

            if (startTime is null || endTime is null)
            {
                continue;
            }

            var startInstant = ToInstant(startTime, fallbackZone);
            var endInstant = ToInstant(endTime, fallbackZone);

            // Handle date-only all-day events where DTEND is absent (defaults to 1 full day)
            if (!startTime.HasTime && endInstant <= startInstant)
            {
                var nextDay = new LocalDate(startTime.Year, startTime.Month, startTime.Day).PlusDays(1);
                endInstant = fallbackZone.AtStartOfDay(nextDay).ToInstant();
            }

            if (endInstant <= startInstant)
            {
                continue;
            }

            if (startInstant < window.End && window.Start < endInstant)
            {
                busyIntervals.Add(new Interval(startInstant, endInstant));
            }
        }

        return new ParsedIcsFeed(busyIntervals, totalEvents);
    }

    private static Instant ToInstant(CalDateTime calDateTime, DateTimeZone fallbackZone)
    {
        if (calDateTime.IsUtc)
        {
            return Instant.FromDateTimeUtc(DateTime.SpecifyKind(calDateTime.Value, DateTimeKind.Utc));
        }

        if (!string.IsNullOrWhiteSpace(calDateTime.TzId))
        {
            var zone = DateTimeZoneProviders.Tzdb.GetZoneOrNull(calDateTime.TzId);
            if (zone is not null)
            {
                var local = LocalDateTime.FromDateTime(calDateTime.Value);
                return zone.AtLeniently(local).ToInstant();
            }

            // Fallback to Ical.Net's own AsUtc conversion (handles Windows TZIDs like "W. Europe Standard Time")
            return Instant.FromDateTimeUtc(DateTime.SpecifyKind(calDateTime.AsUtc, DateTimeKind.Utc));
        }

        // Floating time or all-day VALUE=DATE -> interpret in host's configured timezone
        var localFloating = LocalDateTime.FromDateTime(calDateTime.Value);
        return fallbackZone.AtLeniently(localFloating).ToInstant();
    }
}
