using Hangfire;
using MeetMesh.Core.Calendar;
using MeetMesh.Core.Data;
using MeetMesh.Core.Entities;
using MeetMesh.Core.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NodaTime;

namespace MeetMesh.SyncWorker.Jobs;

public sealed class WebhookRenewalJob(
    ICalendarProvider calendarProvider,
    IOptions<MeetMeshOptions> options,
    ILogger<WebhookRenewalJob> logger)
{
    public const string JobId = "meetmesh-webhook-renewal";

    public async Task RenewExpiringWatchesAsync(CancellationToken ct = default)
    {
        var baseUrl = options.Value.PublicBaseUrl.TrimEnd('/');
        Uri.TryCreate($"{baseUrl}/api/webhooks/google", UriKind.Absolute, out var callbackUri);

        var renewed = await calendarProvider.RenewExpiringWatchesAsync(
            userId: null,
            webhookCallbackUrl: callbackUri,
            renewBeforeExpiry: Duration.FromHours(24),
            ct: ct);

        if (renewed > 0)
        {
            logger.LogInformation("Renewed {Count} expiring Google Calendar watch channel(s).", renewed);
        }
    }
}

public sealed class PeriodicPollSyncJob(
    MeetMeshDbContext db,
    IBackgroundJobClient backgroundJobs,
    IClock clock,
    ILogger<PeriodicPollSyncJob> logger)
{
    public const string JobId = "meetmesh-periodic-poll-sync";

    public async Task EnqueueActivePollsAsync(CancellationToken ct = default)
    {
        var now = clock.GetCurrentInstant();
        var activePolls = await db.SyncedPolls
            .Where(p => p.IsEnabled && p.SyncStatus != PollSyncStatus.Archived && p.SyncStatus != PollSyncStatus.ActionRequired)
            .ToListAsync(ct);

        var archivedCount = 0;
        var enqueuedCount = 0;

        foreach (var poll in activePolls)
        {
            if (poll.LatestCandidateEndAt.HasValue && poll.LatestCandidateEndAt.Value <= now)
            {
                poll.SyncStatus = PollSyncStatus.Archived;
                poll.IsEnabled = false;
                poll.UpdatedAt = now;
                archivedCount++;
                continue;
            }

            backgroundJobs.Enqueue<IPollSyncJob>(job => job.SyncPollAsync(poll.Id, CancellationToken.None));
            enqueuedCount++;
        }

        if (archivedCount > 0)
        {
            await db.SaveChangesAsync(ct);
        }

        logger.LogInformation(
            "Periodic poll sync complete: enqueued {Enqueued}, auto-archived {Archived}.",
            enqueuedCount, archivedCount);
    }
}
