using System.Security.Cryptography;
using MeetMesh.Core.Data;
using MeetMesh.Core.Entities;
using MeetMesh.Core.Security;
using Microsoft.EntityFrameworkCore;
using NodaTime;

namespace MeetMesh.Core.Calendar;

public sealed class MockCalendarProvider(
    MeetMeshDbContext db,
    ITokenProtector tokenProtector,
    IClock clock) : ICalendarProvider
{
    public bool IsMock => true;

    public Uri BuildAuthorizationUrl(string state, Uri redirectUri)
    {
        var sep = redirectUri.Query.Length > 0 ? "&" : "?";
        return new Uri($"{redirectUri}{sep}code=mock-auth-code&state={Uri.EscapeDataString(state)}");
    }

    public async Task<UserConnection> CompleteAuthorizationAsync(
        Guid userId,
        string code,
        Uri redirectUri,
        Uri? webhookCallbackUrl,
        CancellationToken ct = default)
    {
        var now = clock.GetCurrentInstant();
        var user = await db.Users.FirstAsync(u => u.Id == userId, ct);

        var connection = await db.UserConnections
            .Include(c => c.MonitoredCalendars)
            .FirstOrDefaultAsync(c => c.UserId == userId, ct);

        if (connection is null)
        {
            connection = new UserConnection
            {
                UserId = userId,
                GoogleEmail = user.Email,
                EncryptedRefreshToken = tokenProtector.Protect($"mock-refresh-token:{userId}"),
                EncryptedAccessToken = tokenProtector.Protect($"mock-access-token:{userId}"),
                AccessTokenExpiresAt = now + Duration.FromHours(1),
                ConnectedAt = now,
                UpdatedAt = now
            };

            connection.MonitoredCalendars.Add(CreateMockCalendar(connection, "primary", "Primary Calendar", isPrimary: true, isEnabled: true, now));
            connection.MonitoredCalendars.Add(CreateMockCalendar(connection, "work@mock.meetmesh.local", "Work Schedule", isPrimary: false, isEnabled: true, now));
            connection.MonitoredCalendars.Add(CreateMockCalendar(connection, "family@mock.meetmesh.local", "Personal / Family", isPrimary: false, isEnabled: false, now));

            db.UserConnections.Add(connection);
        }
        else
        {
            connection.UpdatedAt = now;
            foreach (var cal in connection.MonitoredCalendars.Where(c => c.IsEnabled))
            {
                AssignMockWatch(cal, now);
            }
        }

        // Seed one realistic mock busy event tomorrow 10:00–11:00 UTC if none exist
        var hasMockEvents = await db.MockBusyEvents.AnyAsync(e => e.UserId == userId, ct);
        if (!hasMockEvents)
        {
            var tomorrow = now.InUtc().Date.PlusDays(1);
            var start = tomorrow.At(new LocalTime(10, 0)).InUtc().ToInstant();
            var end = tomorrow.At(new LocalTime(11, 0)).InUtc().ToInstant();
            db.MockBusyEvents.Add(new MockBusyEvent
            {
                UserId = userId,
                CalendarId = "primary",
                Title = "Team Standup (Mock Google Event)",
                TimeSlot = new Interval(start, end),
                CreatedAt = now
            });
        }

        await db.SaveChangesAsync(ct);
        return connection;
    }

    public async Task<IReadOnlyList<MonitoredCalendar>> RefreshCalendarListAsync(Guid userId, CancellationToken ct = default)
    {
        var connection = await db.UserConnections
            .Include(c => c.MonitoredCalendars)
            .FirstOrDefaultAsync(c => c.UserId == userId, ct)
            ?? throw new InvalidOperationException("Mock Google Calendar is not connected.");

        return connection.MonitoredCalendars.OrderByDescending(c => c.IsPrimary).ThenBy(c => c.Summary).ToList();
    }

    public async Task<IReadOnlyList<MonitoredCalendar>> UpdateCalendarSelectionAsync(
        Guid userId,
        IReadOnlyCollection<string> enabledCalendarIds,
        Uri? webhookCallbackUrl,
        CancellationToken ct = default)
    {
        var connection = await db.UserConnections
            .Include(c => c.MonitoredCalendars)
            .FirstOrDefaultAsync(c => c.UserId == userId, ct)
            ?? throw new InvalidOperationException("Mock Google Calendar is not connected.");

        var enabledSet = new HashSet<string>(enabledCalendarIds, StringComparer.OrdinalIgnoreCase);
        var now = clock.GetCurrentInstant();

        foreach (var cal in connection.MonitoredCalendars)
        {
            var shouldEnable = enabledSet.Contains(cal.GoogleCalendarId);
            cal.IsEnabled = shouldEnable;
            if (shouldEnable && cal.WebhookChannelId is null)
            {
                AssignMockWatch(cal, now);
            }
            else if (!shouldEnable)
            {
                cal.WebhookChannelId = null;
                cal.WebhookResourceId = null;
                cal.WebhookChannelToken = null;
                cal.WebhookExpiresAt = null;
            }
        }

        await db.SaveChangesAsync(ct);
        return connection.MonitoredCalendars.OrderByDescending(c => c.IsPrimary).ThenBy(c => c.Summary).ToList();
    }

    public async Task<int> RenewExpiringWatchesAsync(
        Guid? userId,
        Uri? webhookCallbackUrl,
        Duration renewBeforeExpiry,
        CancellationToken ct = default)
    {
        var now = clock.GetCurrentInstant();
        var query = db.UserConnections.Include(c => c.MonitoredCalendars).AsQueryable();
        if (userId.HasValue)
        {
            query = query.Where(c => c.UserId == userId.Value);
        }

        var connections = await query.ToListAsync(ct);
        var renewed = 0;

        foreach (var connection in connections)
        {
            foreach (var cal in connection.MonitoredCalendars.Where(c => c.IsEnabled))
            {
                AssignMockWatch(cal, now);
                renewed++;
            }
        }

        if (renewed > 0)
        {
            await db.SaveChangesAsync(ct);
        }

        return renewed;
    }

    public async Task DisconnectAsync(Guid userId, CancellationToken ct = default)
    {
        var connection = await db.UserConnections.FirstOrDefaultAsync(c => c.UserId == userId, ct);
        if (connection is not null)
        {
            db.UserConnections.Remove(connection);
            await db.SaveChangesAsync(ct);
        }
    }

    public async Task<IReadOnlyList<Interval>> GetBusyIntervalsAsync(
        Guid userId,
        Interval window,
        CancellationToken ct = default)
    {
        var connection = await db.UserConnections
            .Include(c => c.MonitoredCalendars)
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.UserId == userId, ct)
            ?? throw new InvalidOperationException("Google Calendar is not connected.");

        var enabledIds = connection.MonitoredCalendars
            .Where(c => c.IsEnabled)
            .Select(c => c.GoogleCalendarId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var results = new List<Interval>();

        if (enabledIds.Count > 0)
        {
            var mockEvents = await db.MockBusyEvents
                .AsNoTracking()
                .Where(e => e.UserId == userId && enabledIds.Contains(e.CalendarId))
                .Select(e => e.TimeSlot)
                .ToListAsync(ct);

            results.AddRange(mockEvents.Where(slot => slot.Start < window.End && window.Start < slot.End));
        }

        var localBookings = await db.Bookings
            .AsNoTracking()
            .Where(b => b.UserId == userId && b.Status == BookingStatus.Confirmed)
            .Select(b => b.TimeSlot)
            .ToListAsync(ct);

        results.AddRange(localBookings.Where(slot => slot.Start < window.End && window.Start < slot.End));
        return results;
    }

    private static MonitoredCalendar CreateMockCalendar(
        UserConnection connection,
        string calendarId,
        string summary,
        bool isPrimary,
        bool isEnabled,
        Instant now)
    {
        var cal = new MonitoredCalendar
        {
            UserConnection = connection,
            GoogleCalendarId = calendarId,
            Summary = summary,
            IsPrimary = isPrimary,
            IsEnabled = isEnabled
        };

        if (isEnabled)
        {
            AssignMockWatch(cal, now);
        }

        return cal;
    }

    private static void AssignMockWatch(MonitoredCalendar cal, Instant now)
    {
        cal.WebhookChannelId = $"mock-ch-{Guid.NewGuid():N}";
        cal.WebhookResourceId = $"mock-res-{Guid.NewGuid():N}";
        cal.WebhookChannelToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        cal.WebhookExpiresAt = now + Duration.FromDays(7);
    }
}
