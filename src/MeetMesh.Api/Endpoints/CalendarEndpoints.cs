using System.Security.Claims;
using Hangfire;
using MeetMesh.Api.Auth;
using MeetMesh.Core.Calendar;
using MeetMesh.Core.Data;
using MeetMesh.Core.Entities;
using MeetMesh.Core.Options;
using MeetMesh.SyncWorker.Jobs;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NodaTime;
using NodaTime.Text;

namespace MeetMesh.Api.Endpoints;

public static class CalendarEndpoints
{
    public sealed record UpdateCalendarSelectionRequest(List<string> EnabledCalendarIds);
    public sealed record CreateMockBusyEventRequest(string CalendarId, string Title, string StartIso, string EndIso);

    public static IEndpointRouteBuilder MapCalendarEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/calendars").RequireAuthorization();

        group.MapGet("", async (
            ClaimsPrincipal principal,
            MeetMeshDbContext db,
            IClock clock,
            CancellationToken ct) =>
        {
            var user = await principal.GetRequiredCurrentUserAsync(db, clock, ct);
            var connection = await db.UserConnections
                .AsNoTracking()
                .Include(c => c.MonitoredCalendars)
                .FirstOrDefaultAsync(c => c.UserId == user.Id, ct);

            if (connection is null)
            {
                return Results.Ok(new CalendarConnectionSummary(false, null, null, []));
            }

            var calendars = connection.MonitoredCalendars
                .OrderByDescending(c => c.IsPrimary)
                .ThenBy(c => c.Summary)
                .Select(c => new MonitoredCalendarDto(
                    c.Id,
                    c.GoogleCalendarId,
                    c.Summary,
                    c.IsPrimary,
                    c.IsEnabled,
                    c.WebhookChannelId,
                    c.WebhookExpiresAt))
                .ToList();

            return Results.Ok(new CalendarConnectionSummary(
                true,
                connection.GoogleEmail,
                connection.ConnectedAt,
                calendars));
        });

        group.MapGet("/connect", async (
            ClaimsPrincipal principal,
            HttpContext httpContext,
            MeetMeshDbContext db,
            ICalendarProvider calendarProvider,
            IDataProtectionProvider dataProtection,
            IOptions<MeetMeshOptions> options,
            IClock clock,
            CancellationToken ct) =>
        {
            var user = await principal.GetRequiredCurrentUserAsync(db, clock, ct);
            var redirectUri = BuildCallbackUri(httpContext, options.Value);

            if (calendarProvider.IsMock)
            {
                var webhookUri = BuildWebhookUri(httpContext, options.Value);
                await calendarProvider.CompleteAuthorizationAsync(user.Id, "mock-code", redirectUri, webhookUri, ct);
                return Results.Redirect("/?calendar=connected");
            }

            var stateProtector = dataProtection.CreateProtector("MeetMesh.GoogleOAuthState.v1");
            var statePayload = $"{user.Id:N}|{clock.GetCurrentInstant().ToUnixTimeSeconds()}";
            var state = stateProtector.Protect(statePayload);

            var authUrl = calendarProvider.BuildAuthorizationUrl(state, redirectUri);
            return Results.Redirect(authUrl.ToString());
        });

        group.MapPost("/connect", async (
            ClaimsPrincipal principal,
            HttpContext httpContext,
            MeetMeshDbContext db,
            ICalendarProvider calendarProvider,
            IOptions<MeetMeshOptions> options,
            IClock clock,
            CancellationToken ct) =>
        {
            if (!calendarProvider.IsMock)
            {
                return Results.BadRequest(new { error = "Use GET /api/calendars/connect for real Google OAuth." });
            }

            var user = await principal.GetRequiredCurrentUserAsync(db, clock, ct);
            var redirectUri = BuildCallbackUri(httpContext, options.Value);
            var webhookUri = BuildWebhookUri(httpContext, options.Value);
            await calendarProvider.CompleteAuthorizationAsync(user.Id, "mock-code", redirectUri, webhookUri, ct);
            return Results.Ok(new { connected = true });
        });

        group.MapGet("/callback", async (
            string? code,
            string? state,
            string? error,
            ClaimsPrincipal principal,
            HttpContext httpContext,
            MeetMeshDbContext db,
            ICalendarProvider calendarProvider,
            IDataProtectionProvider dataProtection,
            IOptions<MeetMeshOptions> options,
            IClock clock,
            CancellationToken ct) =>
        {
            if (!string.IsNullOrWhiteSpace(error) || string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(state))
            {
                return Results.Redirect($"/?calendarError={Uri.EscapeDataString(error ?? "missing_code")}");
            }

            var user = await principal.GetRequiredCurrentUserAsync(db, clock, ct);
            var stateProtector = dataProtection.CreateProtector("MeetMesh.GoogleOAuthState.v1");

            string unprotected;
            try
            {
                unprotected = stateProtector.Unprotect(state);
            }
            catch
            {
                return Results.Redirect("/?calendarError=invalid_state");
            }

            var parts = unprotected.Split('|');
            if (parts.Length != 2 ||
                !Guid.TryParseExact(parts[0], "N", out var stateUserId) ||
                stateUserId != user.Id ||
                !long.TryParse(parts[1], out var issuedUnix) ||
                clock.GetCurrentInstant().ToUnixTimeSeconds() - issuedUnix > 900)
            {
                return Results.Redirect("/?calendarError=expired_state");
            }

            var redirectUri = BuildCallbackUri(httpContext, options.Value);
            var webhookUri = BuildWebhookUri(httpContext, options.Value);
            await calendarProvider.CompleteAuthorizationAsync(user.Id, code, redirectUri, webhookUri, ct);
            return Results.Redirect("/?calendar=connected");
        });

        group.MapPost("/refresh", async (
            ClaimsPrincipal principal,
            MeetMeshDbContext db,
            ICalendarProvider calendarProvider,
            IClock clock,
            CancellationToken ct) =>
        {
            var user = await principal.GetRequiredCurrentUserAsync(db, clock, ct);
            var calendars = await calendarProvider.RefreshCalendarListAsync(user.Id, ct);
            return Results.Ok(calendars.Select(c => new MonitoredCalendarDto(
                c.Id, c.GoogleCalendarId, c.Summary, c.IsPrimary, c.IsEnabled, c.WebhookChannelId, c.WebhookExpiresAt)));
        });

        group.MapPut("/selection", async (
            UpdateCalendarSelectionRequest request,
            ClaimsPrincipal principal,
            HttpContext httpContext,
            MeetMeshDbContext db,
            ICalendarProvider calendarProvider,
            IBackgroundJobClient backgroundJobs,
            IOptions<MeetMeshOptions> options,
            IClock clock,
            CancellationToken ct) =>
        {
            var user = await principal.GetRequiredCurrentUserAsync(db, clock, ct);
            var webhookUri = BuildWebhookUri(httpContext, options.Value);
            var updated = await calendarProvider.UpdateCalendarSelectionAsync(
                user.Id,
                request.EnabledCalendarIds ?? [],
                webhookUri,
                ct);

            var activePollIds = await db.SyncedPolls
                .AsNoTracking()
                .Where(p => p.UserId == user.Id && p.IsEnabled && p.SyncStatus != PollSyncStatus.Archived)
                .Select(p => p.Id)
                .ToListAsync(ct);

            foreach (var pollId in activePollIds)
            {
                backgroundJobs.Enqueue<IPollSyncJob>(job => job.SyncPollAsync(pollId, CancellationToken.None));
            }

            return Results.Ok(updated.Select(c => new MonitoredCalendarDto(
                c.Id, c.GoogleCalendarId, c.Summary, c.IsPrimary, c.IsEnabled, c.WebhookChannelId, c.WebhookExpiresAt)));
        });

        group.MapPost("/watch/renew", async (
            ClaimsPrincipal principal,
            HttpContext httpContext,
            MeetMeshDbContext db,
            ICalendarProvider calendarProvider,
            IOptions<MeetMeshOptions> options,
            IClock clock,
            CancellationToken ct) =>
        {
            var user = await principal.GetRequiredCurrentUserAsync(db, clock, ct);
            var webhookUri = BuildWebhookUri(httpContext, options.Value);
            var renewed = await calendarProvider.RenewExpiringWatchesAsync(
                user.Id,
                webhookUri,
                Duration.FromDays(30),
                ct);
            return Results.Ok(new { renewed });
        });

        group.MapDelete("/disconnect", async (
            ClaimsPrincipal principal,
            MeetMeshDbContext db,
            ICalendarProvider calendarProvider,
            IClock clock,
            CancellationToken ct) =>
        {
            var user = await principal.GetRequiredCurrentUserAsync(db, clock, ct);
            await calendarProvider.DisconnectAsync(user.Id, ct);
            return Results.NoContent();
        });

        // Dev/Mock provider endpoints (strictly guarded by UseMockProviders)
        var devGroup = app.MapGroup("/api/dev").RequireAuthorization();

        devGroup.MapGet("/busy-events", async (
            ClaimsPrincipal principal,
            MeetMeshDbContext db,
            IOptions<MeetMeshOptions> options,
            IClock clock,
            CancellationToken ct) =>
        {
            if (!options.Value.UseMockProviders) return Results.NotFound();

            var user = await principal.GetRequiredCurrentUserAsync(db, clock, ct);
            var events = await db.MockBusyEvents
                .AsNoTracking()
                .Where(e => e.UserId == user.Id)
                .OrderBy(e => e.TimeSlot.Start)
                .Select(e => new
                {
                    id = e.Id,
                    calendarId = e.CalendarId,
                    title = e.Title,
                    start = InstantPattern.ExtendedIso.Format(e.TimeSlot.Start),
                    end = InstantPattern.ExtendedIso.Format(e.TimeSlot.End)
                })
                .ToListAsync(ct);

            return Results.Ok(events);
        });

        devGroup.MapPost("/busy-events", async (
            CreateMockBusyEventRequest req,
            ClaimsPrincipal principal,
            MeetMeshDbContext db,
            IOptions<MeetMeshOptions> options,
            IClock clock,
            CancellationToken ct) =>
        {
            if (!options.Value.UseMockProviders) return Results.NotFound();

            var startParsed = InstantPattern.ExtendedIso.Parse(req.StartIso);
            var endParsed = InstantPattern.ExtendedIso.Parse(req.EndIso);
            if (!startParsed.Success || !endParsed.Success || endParsed.Value <= startParsed.Value)
            {
                return Results.BadRequest(new { error = "Provide valid ISO-8601 UTC start/end timestamps with end > start." });
            }

            var user = await principal.GetRequiredCurrentUserAsync(db, clock, ct);
            var entity = new MockBusyEvent
            {
                UserId = user.Id,
                CalendarId = string.IsNullOrWhiteSpace(req.CalendarId) ? "primary" : req.CalendarId.Trim(),
                Title = string.IsNullOrWhiteSpace(req.Title) ? "Busy Event" : req.Title.Trim(),
                TimeSlot = new Interval(startParsed.Value, endParsed.Value),
                CreatedAt = clock.GetCurrentInstant()
            };

            db.MockBusyEvents.Add(entity);
            await db.SaveChangesAsync(ct);

            return Results.Created($"/api/dev/busy-events/{entity.Id}", new
            {
                id = entity.Id,
                calendarId = entity.CalendarId,
                title = entity.Title,
                start = InstantPattern.ExtendedIso.Format(entity.TimeSlot.Start),
                end = InstantPattern.ExtendedIso.Format(entity.TimeSlot.End)
            });
        });

        devGroup.MapDelete("/busy-events/{id:guid}", async (
            Guid id,
            ClaimsPrincipal principal,
            MeetMeshDbContext db,
            IOptions<MeetMeshOptions> options,
            IClock clock,
            CancellationToken ct) =>
        {
            if (!options.Value.UseMockProviders) return Results.NotFound();

            var user = await principal.GetRequiredCurrentUserAsync(db, clock, ct);
            var entity = await db.MockBusyEvents.FirstOrDefaultAsync(e => e.Id == id && e.UserId == user.Id, ct);
            if (entity is null) return Results.NotFound();

            db.MockBusyEvents.Remove(entity);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        devGroup.MapPost("/webhooks/simulate", async (
            ClaimsPrincipal principal,
            MeetMeshDbContext db,
            IBackgroundJobClient backgroundJobs,
            IOptions<MeetMeshOptions> options,
            IClock clock,
            CancellationToken ct) =>
        {
            if (!options.Value.UseMockProviders) return Results.NotFound();

            var user = await principal.GetRequiredCurrentUserAsync(db, clock, ct);
            var activePolls = await db.SyncedPolls
                .Where(p => p.UserId == user.Id && p.IsEnabled && p.SyncStatus != PollSyncStatus.Archived)
                .ToListAsync(ct);

            var now = clock.GetCurrentInstant();
            foreach (var poll in activePolls)
            {
                poll.SyncStatus = PollSyncStatus.Pending;
                poll.UpdatedAt = now;
            }

            await db.SaveChangesAsync(ct);

            foreach (var poll in activePolls)
            {
                backgroundJobs.Enqueue<IPollSyncJob>(job => job.SyncPollAsync(poll.Id, CancellationToken.None));
            }

            return Results.Ok(new { triggeredPolls = activePolls.Count });
        });

        return app;
    }

    private static Uri BuildCallbackUri(HttpContext httpContext, MeetMeshOptions options)
    {
        var baseUrl = !string.IsNullOrWhiteSpace(options.PublicBaseUrl)
            ? options.PublicBaseUrl.TrimEnd('/')
            : $"{httpContext.Request.Scheme}://{httpContext.Request.Host}";
        return new Uri($"{baseUrl}/api/calendars/callback");
    }

    private static Uri BuildWebhookUri(HttpContext httpContext, MeetMeshOptions options)
    {
        var baseUrl = !string.IsNullOrWhiteSpace(options.PublicBaseUrl)
            ? options.PublicBaseUrl.TrimEnd('/')
            : $"{httpContext.Request.Scheme}://{httpContext.Request.Host}";
        return new Uri($"{baseUrl}/api/webhooks/google");
    }
}
