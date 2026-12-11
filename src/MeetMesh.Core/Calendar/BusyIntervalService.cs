using MeetMesh.Core.Data;
using MeetMesh.Core.Entities;
using Microsoft.EntityFrameworkCore;
using NodaTime;

namespace MeetMesh.Core.Calendar;

public interface IBusyIntervalService
{
    Task<bool> HasAnyCalendarSourceAsync(Guid userId, CancellationToken ct = default);

    Task<IReadOnlyList<Interval>> GetBusyIntervalsAsync(
        Guid userId,
        Interval window,
        string fallbackTimeZoneId,
        CancellationToken ct = default);
}

public sealed class BusyIntervalService(
    MeetMeshDbContext db,
    ICalendarProvider googleCalendarProvider,
    ISubscribedCalendarService subscribedCalendarService) : IBusyIntervalService
{
    public async Task<bool> HasAnyCalendarSourceAsync(Guid userId, CancellationToken ct = default)
    {
        var hasGoogle = await db.UserConnections.AnyAsync(c => c.UserId == userId, ct);
        if (hasGoogle)
        {
            return true;
        }

        return await db.SubscribedCalendars.AnyAsync(s => s.UserId == userId && s.IsEnabled, ct);
    }

    public async Task<IReadOnlyList<Interval>> GetBusyIntervalsAsync(
        Guid userId,
        Interval window,
        string fallbackTimeZoneId,
        CancellationToken ct = default)
    {
        var results = new List<Interval>();

        // 1. Google Calendar FreeBusy (when connected)
        var googleBusy = await googleCalendarProvider.GetBusyIntervalsAsync(userId, window, ct);
        results.AddRange(googleBusy);

        // 2. Subscribed URL Calendars (.ics / webcal feeds)
        var icsBusy = await subscribedCalendarService.GetBusyIntervalsAsync(userId, window, fallbackTimeZoneId, ct);
        results.AddRange(icsBusy);

        // 3. Confirmed local MeetMesh bookings (Phase 3 ready)
        var localBookings = await db.Bookings
            .AsNoTracking()
            .Where(b => b.UserId == userId && b.Status == BookingStatus.Confirmed)
            .Select(b => b.TimeSlot)
            .ToListAsync(ct);

        results.AddRange(localBookings.Where(slot => slot.Start < window.End && window.Start < slot.End));
        return results;
    }
}
