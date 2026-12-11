using System.Collections.Concurrent;
using System.Threading.RateLimiting;
using Hangfire;
using MeetMesh.Core.Calendar;
using MeetMesh.Core.Data;
using MeetMesh.Core.Entities;
using MeetMesh.Core.Security;
using MeetMesh.SyncWorker.Connectors;
using MeetMesh.SyncWorker.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NodaTime;

namespace MeetMesh.SyncWorker.Jobs;

public interface IPollSyncJob
{
    Task SyncPollAsync(Guid syncedPollId, CancellationToken ct = default);
}

public sealed class ProviderRateLimiterRegistry : IDisposable
{
    private readonly ConcurrentDictionary<PollProvider, TokenBucketRateLimiter> _limiters = new();

    public ValueTask<RateLimitLease> AcquireAsync(PollProvider provider, CancellationToken ct)
    {
        var limiter = _limiters.GetOrAdd(provider, p =>
        {
            var (tokenLimit, tokensPerPeriod) = p switch
            {
                PollProvider.Datumprikker => (3, 2),
                PollProvider.LettuceMeet => (10, 5),
                PollProvider.Timeful => (10, 5),
                _ => (10, 5)
            };

            return new TokenBucketRateLimiter(new TokenBucketRateLimiterOptions
            {
                TokenLimit = tokenLimit,
                TokensPerPeriod = tokensPerPeriod,
                ReplenishmentPeriod = TimeSpan.FromSeconds(5),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 50,
                AutoReplenishment = true
            });
        });

        return limiter.AcquireAsync(1, ct);
    }

    public void Dispose()
    {
        foreach (var limiter in _limiters.Values)
        {
            limiter.Dispose();
        }
    }
}

public sealed class PollSyncJob(
    MeetMeshDbContext db,
    IBusyIntervalService busyIntervalService,
    IEnumerable<IPollConnector> connectors,
    ITokenProtector tokenProtector,
    IFailureWebhookNotifier failureWebhookNotifier,
    ProviderRateLimiterRegistry rateLimiters,
    IClock clock,
    ILogger<PollSyncJob> logger) : IPollSyncJob
{
    [DisableConcurrentExecution(timeoutInSeconds: 120)]
    [AutomaticRetry(Attempts = 3, DelaysInSeconds = [30, 120, 300])]
    public async Task SyncPollAsync(Guid syncedPollId, CancellationToken ct = default)
    {
        var poll = await db.SyncedPolls
            .Include(p => p.User)
                .ThenInclude(u => u.Settings)
            .Include(p => p.User)
                .ThenInclude(u => u.Connection)
            .FirstOrDefaultAsync(p => p.Id == syncedPollId, ct);

        if (poll is null || !poll.IsEnabled)
        {
            logger.LogInformation("Skipping sync for poll {PollId}: not found or disabled.", syncedPollId);
            return;
        }

        var now = clock.GetCurrentInstant();
        if (poll.LatestCandidateEndAt.HasValue && poll.LatestCandidateEndAt.Value <= now)
        {
            poll.SyncStatus = PollSyncStatus.Archived;
            poll.IsEnabled = false;
            poll.UpdatedAt = now;
            await db.SaveChangesAsync(ct);
            return;
        }

        var settings = poll.User.Settings ?? new UserSettings { UserId = poll.UserId };
        var attempt = new PollSyncAttempt
        {
            SyncedPollId = poll.Id,
            StartedAt = now,
            Status = PollSyncStatus.Syncing
        };

        poll.SyncStatus = PollSyncStatus.Syncing;
        poll.UpdatedAt = now;
        db.PollSyncAttempts.Add(attempt);
        await db.SaveChangesAsync(ct);

        var hasCalendarSource = await busyIntervalService.HasAnyCalendarSourceAsync(poll.UserId, ct);
        if (!hasCalendarSource)
        {
            await RecordOutcomeAsync(
                poll,
                attempt,
                settings,
                PollSyncResult.ActionRequired(
                    PollSyncErrorCode.CalendarNotConnected,
                    "Connect Google Calendar or subscribe to a URL calendar (.ics) before syncing external polls."),
                ct);
            return;
        }

        var connector = connectors.FirstOrDefault(c => c.Provider == poll.Provider);
        if (connector is null)
        {
            await RecordOutcomeAsync(
                poll,
                attempt,
                settings,
                PollSyncResult.Failure(
                    PollSyncErrorCode.UnexpectedError,
                    $"No connector registered for provider {poll.Provider}."),
                ct);
            return;
        }

        using var lease = await rateLimiters.AcquireAsync(poll.Provider, ct);
        if (!lease.IsAcquired)
        {
            throw new InvalidOperationException($"Rate limit queue saturated for {poll.Provider}; retrying via Hangfire.");
        }

        string? decryptedToken = null;
        if (!string.IsNullOrEmpty(poll.EncryptedProviderToken))
        {
            try
            {
                decryptedToken = tokenProtector.Unprotect(poll.EncryptedProviderToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not decrypt provider token for poll {PollId}", poll.Id);
            }
        }

        PollSyncResult result;
        try
        {
            var syncContext = new PollSyncContext(
                poll,
                settings,
                decryptedToken,
                (window, token) => busyIntervalService.GetBusyIntervalsAsync(poll.UserId, window, settings.TimeZoneId, token));

            result = await connector.SyncAsync(syncContext, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unhandled exception while syncing poll {PollId}", poll.Id);
            result = PollSyncResult.Failure(
                PollSyncErrorCode.UnexpectedError,
                ex.Message,
                transient: true);
        }

        await RecordOutcomeAsync(poll, attempt, settings, result, ct);

        if (result.Status == PollSyncStatus.Failed && result.IsTransientFailure)
        {
            // Surface exception to Hangfire so exponential retry kicks in for transient errors
            throw new TransientPollSyncException(result.ErrorMessage ?? "Transient poll sync failure.");
        }
    }

    private async Task RecordOutcomeAsync(
        SyncedPoll poll,
        PollSyncAttempt attempt,
        UserSettings settings,
        PollSyncResult result,
        CancellationToken ct)
    {
        var completedAt = clock.GetCurrentInstant();
        attempt.CompletedAt = completedAt;
        attempt.Status = result.Status;
        attempt.SlotsEvaluated = result.SlotsEvaluated;
        attempt.SlotsMarkedAvailable = result.SlotsMarkedAvailable;
        attempt.SlotsMarkedMaybe = result.SlotsMarkedMaybe;
        attempt.ErrorCode = result.ErrorCode;
        attempt.ErrorMessage = result.ErrorMessage;

        poll.SyncStatus = result.Status;
        poll.UpdatedAt = completedAt;

        if (!string.IsNullOrWhiteSpace(result.PollTitle))
        {
            poll.Title = result.PollTitle;
        }

        if (!string.IsNullOrWhiteSpace(result.ExternalResponseId))
        {
            poll.ExternalResponseId = result.ExternalResponseId;
        }

        if (result.LatestCandidateEndAt.HasValue)
        {
            poll.LatestCandidateEndAt = result.LatestCandidateEndAt;
        }

        switch (result.Status)
        {
            case PollSyncStatus.Synced:
                poll.LastSyncedAt = completedAt;
                poll.LastErrorCode = PollSyncErrorCode.None;
                poll.LastErrorMessage = null;
                poll.ConsecutiveFailures = 0;
                break;

            case PollSyncStatus.Archived:
                poll.IsEnabled = false;
                poll.LastErrorCode = PollSyncErrorCode.None;
                poll.LastErrorMessage = result.ErrorMessage;
                poll.ConsecutiveFailures = 0;
                break;

            case PollSyncStatus.Failed:
            case PollSyncStatus.ActionRequired:
                poll.LastErrorCode = result.ErrorCode;
                poll.LastErrorMessage = result.ErrorMessage;
                poll.ConsecutiveFailures++;
                break;
        }

        await db.SaveChangesAsync(ct);

        if (result.Status is PollSyncStatus.Failed or PollSyncStatus.ActionRequired &&
            !string.IsNullOrWhiteSpace(settings.FailureWebhookUrl))
        {
            await failureWebhookNotifier.NotifyPollFailureAsync(
                settings.FailureWebhookUrl,
                poll,
                result.ErrorCode,
                result.ErrorMessage ?? "Poll sync failed.",
                ct);
        }
    }
}

public sealed class TransientPollSyncException(string message) : Exception(message);
