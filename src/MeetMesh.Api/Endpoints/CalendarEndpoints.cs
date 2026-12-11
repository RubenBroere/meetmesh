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

namespace MeetMesh.Api.Endpoints;

public static class CalendarEndpoints
{
    public sealed record UpdateCalendarSelectionRequest(List<string> EnabledCalendarIds);
    public sealed record CreateSubscriptionRequest(string Name, string FeedUrl);
    public sealed record UpdateSubscriptionRequest(string? Name, bool? IsEnabled);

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

            var subscriptions = await db.SubscribedCalendars
                .AsNoTracking()
                .Where(s => s.UserId == user.Id)
                .OrderBy(s => s.Name)
                .Select(s => ToDto(s))
                .ToListAsync(ct);

            if (connection is null)
            {
                return Results.Ok(new CalendarConnectionSummary(false, null, null, [], subscriptions));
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
                calendars,
                subscriptions));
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

            var stateProtector = dataProtection.CreateProtector("MeetMesh.GoogleOAuthState.v1");
            var statePayload = $"{user.Id:N}|{clock.GetCurrentInstant().ToUnixTimeSeconds()}";
            var state = stateProtector.Protect(statePayload);

            try
            {
                var authUrl = calendarProvider.BuildAuthorizationUrl(state, redirectUri);
                return Results.Redirect(authUrl.ToString());
            }
            catch (InvalidOperationException ex)
            {
                return Results.Redirect($"/?calendarError={Uri.EscapeDataString(ex.Message)}");
            }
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

            await EnqueueActivePollsAsync(db, backgroundJobs, user.Id, ct);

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

        // Subscribed URL Calendars (iCalendar / .ics / webcal:// feeds)
        var subsGroup = group.MapGroup("/subscriptions");

        subsGroup.MapGet("", async (
            ClaimsPrincipal principal,
            MeetMeshDbContext db,
            IClock clock,
            CancellationToken ct) =>
        {
            var user = await principal.GetRequiredCurrentUserAsync(db, clock, ct);
            var subs = await db.SubscribedCalendars
                .AsNoTracking()
                .Where(s => s.UserId == user.Id)
                .OrderBy(s => s.Name)
                .Select(s => ToDto(s))
                .ToListAsync(ct);

            return Results.Ok(subs);
        });

        subsGroup.MapPost("", async (
            CreateSubscriptionRequest request,
            ClaimsPrincipal principal,
            MeetMeshDbContext db,
            ISubscribedCalendarService subscribedCalendarService,
            IBackgroundJobClient backgroundJobs,
            IClock clock,
            CancellationToken ct) =>
        {
            var user = await principal.GetRequiredCurrentUserAsync(db, clock, ct);
            try
            {
                var created = await subscribedCalendarService.SubscribeAsync(
                    user.Id,
                    request.Name,
                    request.FeedUrl,
                    ct);

                await EnqueueActivePollsAsync(db, backgroundJobs, user.Id, ct);
                return Results.Created($"/api/calendars/subscriptions/{created.Id}", ToDto(created));
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("already subscribed", StringComparison.OrdinalIgnoreCase))
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        subsGroup.MapPatch("/{id:guid}", async (
            Guid id,
            UpdateSubscriptionRequest request,
            ClaimsPrincipal principal,
            MeetMeshDbContext db,
            IBackgroundJobClient backgroundJobs,
            IClock clock,
            CancellationToken ct) =>
        {
            var user = await principal.GetRequiredCurrentUserAsync(db, clock, ct);
            var sub = await db.SubscribedCalendars.FirstOrDefaultAsync(s => s.Id == id && s.UserId == user.Id, ct);
            if (sub is null)
            {
                return Results.NotFound();
            }

            if (!string.IsNullOrWhiteSpace(request.Name))
            {
                sub.Name = request.Name.Trim();
            }

            var enabledChanged = request.IsEnabled.HasValue && sub.IsEnabled != request.IsEnabled.Value;
            if (request.IsEnabled.HasValue)
            {
                sub.IsEnabled = request.IsEnabled.Value;
            }

            sub.UpdatedAt = clock.GetCurrentInstant();
            await db.SaveChangesAsync(ct);

            if (enabledChanged)
            {
                await EnqueueActivePollsAsync(db, backgroundJobs, user.Id, ct);
            }

            return Results.Ok(ToDto(sub));
        });

        subsGroup.MapPost("/{id:guid}/sync", async (
            Guid id,
            ClaimsPrincipal principal,
            MeetMeshDbContext db,
            ISubscribedCalendarService subscribedCalendarService,
            IBackgroundJobClient backgroundJobs,
            IClock clock,
            CancellationToken ct) =>
        {
            var user = await principal.GetRequiredCurrentUserAsync(db, clock, ct);
            try
            {
                var updated = await subscribedCalendarService.RefreshAsync(user.Id, id, ct);
                if (updated.IsEnabled && updated.LastError is null)
                {
                    await EnqueueActivePollsAsync(db, backgroundJobs, user.Id, ct);
                }

                return Results.Ok(ToDto(updated));
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound();
            }
        });

        subsGroup.MapDelete("/{id:guid}", async (
            Guid id,
            ClaimsPrincipal principal,
            MeetMeshDbContext db,
            IBackgroundJobClient backgroundJobs,
            IClock clock,
            CancellationToken ct) =>
        {
            var user = await principal.GetRequiredCurrentUserAsync(db, clock, ct);
            var sub = await db.SubscribedCalendars.FirstOrDefaultAsync(s => s.Id == id && s.UserId == user.Id, ct);
            if (sub is null)
            {
                return Results.NotFound();
            }

            db.SubscribedCalendars.Remove(sub);
            await db.SaveChangesAsync(ct);

            await EnqueueActivePollsAsync(db, backgroundJobs, user.Id, ct);
            return Results.NoContent();
        });

        return app;
    }

    private static async Task EnqueueActivePollsAsync(
        MeetMeshDbContext db,
        IBackgroundJobClient backgroundJobs,
        Guid userId,
        CancellationToken ct)
    {
        var activePollIds = await db.SyncedPolls
            .AsNoTracking()
            .Where(p => p.UserId == userId && p.IsEnabled && p.SyncStatus != PollSyncStatus.Archived)
            .Select(p => p.Id)
            .ToListAsync(ct);

        foreach (var pollId in activePollIds)
        {
            backgroundJobs.Enqueue<IPollSyncJob>(job => job.SyncPollAsync(pollId, CancellationToken.None));
        }
    }

    private static SubscribedCalendarDto ToDto(SubscribedCalendar s) => new(
        s.Id,
        s.Name,
        s.FeedUrl,
        s.IsEnabled,
        s.LastSyncedAt,
        s.LastEventCount,
        s.LastError,
        s.CreatedAt);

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
