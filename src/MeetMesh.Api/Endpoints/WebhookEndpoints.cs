using System.Security.Cryptography;
using System.Text;
using Hangfire;
using MeetMesh.Core.Data;
using MeetMesh.Core.Entities;
using MeetMesh.SyncWorker.Jobs;
using Microsoft.EntityFrameworkCore;
using NodaTime;

namespace MeetMesh.Api.Endpoints;

public static class WebhookEndpoints
{
    public static IEndpointRouteBuilder MapWebhookEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/webhooks/google", async (
            HttpContext httpContext,
            MeetMeshDbContext db,
            IBackgroundJobClient backgroundJobs,
            IClock clock,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("MeetMesh.GoogleWebhook");

            var channelId = httpContext.Request.Headers["X-Goog-Channel-ID"].FirstOrDefault();
            var channelToken = httpContext.Request.Headers["X-Goog-Channel-Token"].FirstOrDefault();
            var resourceState = httpContext.Request.Headers["X-Goog-Resource-State"].FirstOrDefault();

            if (string.IsNullOrWhiteSpace(channelId) || string.IsNullOrWhiteSpace(channelToken))
            {
                return Results.Unauthorized();
            }

            var calendar = await db.MonitoredCalendars
                .Include(c => c.UserConnection)
                .FirstOrDefaultAsync(c => c.WebhookChannelId == channelId, ct);

            if (calendar is null || string.IsNullOrEmpty(calendar.WebhookChannelToken))
            {
                logger.LogWarning("Received Google webhook for unknown channel ID {ChannelId}", channelId);
                return Results.Unauthorized();
            }

            var expectedBytes = Encoding.UTF8.GetBytes(calendar.WebhookChannelToken);
            var providedBytes = Encoding.UTF8.GetBytes(channelToken);
            if (!CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes))
            {
                logger.LogWarning("Rejected Google webhook with invalid token for channel {ChannelId}", channelId);
                return Results.Unauthorized();
            }

            // Initial channel verification ping from Google
            if (string.Equals(resourceState, "sync", StringComparison.OrdinalIgnoreCase))
            {
                logger.LogInformation("Acknowledged Google Calendar watch sync ping for channel {ChannelId}", channelId);
                return Results.Ok(new { acknowledged = true, state = "sync" });
            }

            if (!calendar.IsEnabled)
            {
                return Results.Ok(new { ignored = true, reason = "calendar_disabled" });
            }

            var userId = calendar.UserConnection.UserId;
            var activePolls = await db.SyncedPolls
                .Where(p => p.UserId == userId && p.IsEnabled && p.SyncStatus != PollSyncStatus.Archived)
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

            logger.LogInformation(
                "Google webhook ({State}) on calendar {CalendarId} enqueued {Count} poll sync job(s) for user {UserId}.",
                resourceState, calendar.GoogleCalendarId, activePolls.Count, userId);

            return Results.Ok(new { enqueued = activePolls.Count });
        }).AllowAnonymous();

        return app;
    }
}
