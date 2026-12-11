using System.Security.Claims;
using Hangfire;
using MeetMesh.Api.Auth;
using MeetMesh.Core.Data;
using MeetMesh.Core.Entities;
using MeetMesh.Core.Polls;
using MeetMesh.Core.Security;
using MeetMesh.SyncWorker.Jobs;
using Microsoft.EntityFrameworkCore;
using NodaTime;

namespace MeetMesh.Api.Endpoints;

public static class PollEndpoints
{
    public sealed record CreatePollRequest(
        string PollUrl,
        string? ParticipantName,
        string? ParticipantEmail,
        bool RespectWorkingHours = true,
        bool MarkBufferOverlapAsMaybe = false,
        string? ProviderToken = null);

    public sealed record UpdatePollRequest(
        string? ParticipantName,
        string? ParticipantEmail,
        bool? RespectWorkingHours,
        bool? MarkBufferOverlapAsMaybe,
        bool? IsEnabled,
        string? ProviderToken);

    public sealed record SyncedPollDto(
        Guid Id,
        PollProvider Provider,
        string PollUrl,
        string ExternalPollId,
        string? Title,
        string ParticipantName,
        string? ParticipantEmail,
        bool HasProviderToken,
        bool RespectWorkingHours,
        bool MarkBufferOverlapAsMaybe,
        bool IsEnabled,
        PollSyncStatus SyncStatus,
        PollSyncErrorCode LastErrorCode,
        string? LastErrorMessage,
        int ConsecutiveFailures,
        Instant? LatestCandidateEndAt,
        Instant? LastSyncedAt,
        Instant CreatedAt,
        Instant UpdatedAt,
        PollAttemptSummaryDto? LatestAttempt);

    public sealed record PollAttemptSummaryDto(
        Guid Id,
        Instant StartedAt,
        Instant? CompletedAt,
        PollSyncStatus Status,
        int SlotsEvaluated,
        int SlotsMarkedAvailable,
        int SlotsMarkedMaybe,
        PollSyncErrorCode ErrorCode,
        string? ErrorMessage);

    public static IEndpointRouteBuilder MapPollEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/polls").RequireAuthorization();

        group.MapGet("", async (
            bool? includeArchived,
            ClaimsPrincipal principal,
            MeetMeshDbContext db,
            IClock clock,
            CancellationToken ct) =>
        {
            var user = await principal.GetRequiredCurrentUserAsync(db, clock, ct);
            var query = db.SyncedPolls
                .AsNoTracking()
                .Where(p => p.UserId == user.Id);

            if (includeArchived != true)
            {
                query = query.Where(p => p.SyncStatus != PollSyncStatus.Archived);
            }

            var polls = await query
                .OrderByDescending(p => p.UpdatedAt)
                .Select(p => new
                {
                    Poll = p,
                    LatestAttempt = p.Attempts
                        .OrderByDescending(a => a.StartedAt)
                        .FirstOrDefault()
                })
                .ToListAsync(ct);

            return Results.Ok(polls.Select(x => ToDto(x.Poll, x.LatestAttempt)));
        });

        group.MapPost("", async (
            CreatePollRequest request,
            ClaimsPrincipal principal,
            MeetMeshDbContext db,
            ITokenProtector tokenProtector,
            IBackgroundJobClient backgroundJobs,
            IClock clock,
            CancellationToken ct) =>
        {
            if (!PollUrlParser.TryParse(request.PollUrl, out var parsed, out var parseError) || parsed is null)
            {
                return Results.BadRequest(new { error = parseError ?? "Invalid poll URL." });
            }

            var user = await principal.GetRequiredCurrentUserAsync(db, clock, ct);
            var exists = await db.SyncedPolls.AnyAsync(
                p => p.UserId == user.Id &&
                     p.Provider == parsed.Provider &&
                     p.ExternalPollId == parsed.ExternalPollId,
                ct);

            if (exists)
            {
                return Results.Conflict(new { error = "This poll is already being tracked in your MeetMesh workspace." });
            }

            var now = clock.GetCurrentInstant();
            var participantName = string.IsNullOrWhiteSpace(request.ParticipantName)
                ? user.DisplayName
                : request.ParticipantName.Trim();

            var participantEmail = string.IsNullOrWhiteSpace(request.ParticipantEmail)
                ? user.Email
                : request.ParticipantEmail.Trim();

            var poll = new SyncedPoll
            {
                UserId = user.Id,
                Provider = parsed.Provider,
                PollUrl = parsed.NormalizedUrl,
                ExternalPollId = parsed.ExternalPollId,
                ParticipantName = participantName,
                ParticipantEmail = participantEmail,
                EncryptedProviderToken = string.IsNullOrWhiteSpace(request.ProviderToken)
                    ? null
                    : tokenProtector.Protect(request.ProviderToken.Trim()),
                RespectWorkingHours = request.RespectWorkingHours,
                MarkBufferOverlapAsMaybe = SupportsBufferOverlapAsMaybe(parsed.Provider) && request.MarkBufferOverlapAsMaybe,
                IsEnabled = true,
                SyncStatus = PollSyncStatus.Pending,
                CreatedAt = now,
                UpdatedAt = now
            };

            db.SyncedPolls.Add(poll);
            await db.SaveChangesAsync(ct);

            backgroundJobs.Enqueue<IPollSyncJob>(job => job.SyncPollAsync(poll.Id, CancellationToken.None));

            return Results.Created($"/api/polls/{poll.Id}", ToDto(poll, null));
        });

        group.MapPatch("/{id:guid}", async (
            Guid id,
            UpdatePollRequest request,
            ClaimsPrincipal principal,
            MeetMeshDbContext db,
            ITokenProtector tokenProtector,
            IBackgroundJobClient backgroundJobs,
            IClock clock,
            CancellationToken ct) =>
        {
            var user = await principal.GetRequiredCurrentUserAsync(db, clock, ct);
            var poll = await db.SyncedPolls.FirstOrDefaultAsync(p => p.Id == id && p.UserId == user.Id, ct);
            if (poll is null)
            {
                return Results.NotFound();
            }

            var needsResync = false;
            if (!string.IsNullOrWhiteSpace(request.ParticipantName))
            {
                poll.ParticipantName = request.ParticipantName.Trim();
                needsResync = true;
            }

            if (request.ParticipantEmail is not null)
            {
                poll.ParticipantEmail = string.IsNullOrWhiteSpace(request.ParticipantEmail)
                    ? null
                    : request.ParticipantEmail.Trim();
            }

            if (request.RespectWorkingHours.HasValue && poll.RespectWorkingHours != request.RespectWorkingHours.Value)
            {
                poll.RespectWorkingHours = request.RespectWorkingHours.Value;
                needsResync = true;
            }

            if (request.MarkBufferOverlapAsMaybe.HasValue && SupportsBufferOverlapAsMaybe(poll.Provider) &&
                poll.MarkBufferOverlapAsMaybe != request.MarkBufferOverlapAsMaybe.Value)
            {
                poll.MarkBufferOverlapAsMaybe = request.MarkBufferOverlapAsMaybe.Value;
                needsResync = true;
            }

            if (request.ProviderToken is not null)
            {
                poll.EncryptedProviderToken = string.IsNullOrWhiteSpace(request.ProviderToken)
                    ? null
                    : tokenProtector.Protect(request.ProviderToken.Trim());
                needsResync = true;
            }

            if (request.IsEnabled.HasValue)
            {
                poll.IsEnabled = request.IsEnabled.Value;
                if (poll.IsEnabled && poll.SyncStatus == PollSyncStatus.Archived)
                {
                    poll.SyncStatus = PollSyncStatus.Pending;
                    poll.LatestCandidateEndAt = null;
                    needsResync = true;
                }
            }

            var now = clock.GetCurrentInstant();
            poll.UpdatedAt = now;
            if (needsResync && poll.IsEnabled)
            {
                poll.SyncStatus = PollSyncStatus.Pending;
            }

            await db.SaveChangesAsync(ct);

            if (needsResync && poll.IsEnabled)
            {
                backgroundJobs.Enqueue<IPollSyncJob>(job => job.SyncPollAsync(poll.Id, CancellationToken.None));
            }

            var latestAttempt = await db.PollSyncAttempts
                .AsNoTracking()
                .Where(a => a.SyncedPollId == poll.Id)
                .OrderByDescending(a => a.StartedAt)
                .FirstOrDefaultAsync(ct);

            return Results.Ok(ToDto(poll, latestAttempt));
        });

        group.MapPost("/{id:guid}/sync", async (
            Guid id,
            ClaimsPrincipal principal,
            MeetMeshDbContext db,
            IBackgroundJobClient backgroundJobs,
            IClock clock,
            CancellationToken ct) =>
        {
            var user = await principal.GetRequiredCurrentUserAsync(db, clock, ct);
            var poll = await db.SyncedPolls.FirstOrDefaultAsync(p => p.Id == id && p.UserId == user.Id, ct);
            if (poll is null)
            {
                return Results.NotFound();
            }

            poll.IsEnabled = true;
            poll.SyncStatus = PollSyncStatus.Pending;
            poll.LastErrorCode = PollSyncErrorCode.None;
            poll.LastErrorMessage = null;
            poll.LatestCandidateEndAt = null; // Re-evaluate on manual retry
            poll.UpdatedAt = clock.GetCurrentInstant();
            await db.SaveChangesAsync(ct);

            var jobId = backgroundJobs.Enqueue<IPollSyncJob>(job => job.SyncPollAsync(poll.Id, CancellationToken.None));
            return Results.Accepted($"/api/polls/{poll.Id}", new { pollId = poll.Id, jobId, status = PollSyncStatus.Pending });
        });

        group.MapGet("/{id:guid}/attempts", async (
            Guid id,
            ClaimsPrincipal principal,
            MeetMeshDbContext db,
            IClock clock,
            CancellationToken ct) =>
        {
            var user = await principal.GetRequiredCurrentUserAsync(db, clock, ct);
            var ownsPoll = await db.SyncedPolls.AnyAsync(p => p.Id == id && p.UserId == user.Id, ct);
            if (!ownsPoll)
            {
                return Results.NotFound();
            }

            var attempts = await db.PollSyncAttempts
                .AsNoTracking()
                .Where(a => a.SyncedPollId == id)
                .OrderByDescending(a => a.StartedAt)
                .Take(20)
                .Select(a => new PollAttemptSummaryDto(
                    a.Id,
                    a.StartedAt,
                    a.CompletedAt,
                    a.Status,
                    a.SlotsEvaluated,
                    a.SlotsMarkedAvailable,
                    a.SlotsMarkedMaybe,
                    a.ErrorCode,
                    a.ErrorMessage))
                .ToListAsync(ct);

            return Results.Ok(attempts);
        });

        group.MapDelete("/{id:guid}", async (
            Guid id,
            ClaimsPrincipal principal,
            MeetMeshDbContext db,
            IClock clock,
            CancellationToken ct) =>
        {
            var user = await principal.GetRequiredCurrentUserAsync(db, clock, ct);
            var poll = await db.SyncedPolls.FirstOrDefaultAsync(p => p.Id == id && p.UserId == user.Id, ct);
            if (poll is null)
            {
                return Results.NotFound();
            }

            db.SyncedPolls.Remove(poll);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        return app;
    }

    private static bool SupportsBufferOverlapAsMaybe(PollProvider provider) =>
        provider is PollProvider.Datumprikker or PollProvider.Timeful;

    private static SyncedPollDto ToDto(SyncedPoll poll, PollSyncAttempt? latestAttempt) => new(
        poll.Id,
        poll.Provider,
        poll.PollUrl,
        poll.ExternalPollId,
        poll.Title,
        poll.ParticipantName,
        poll.ParticipantEmail,
        !string.IsNullOrEmpty(poll.EncryptedProviderToken),
        poll.RespectWorkingHours,
        poll.MarkBufferOverlapAsMaybe,
        poll.IsEnabled,
        poll.SyncStatus,
        poll.LastErrorCode,
        poll.LastErrorMessage,
        poll.ConsecutiveFailures,
        poll.LatestCandidateEndAt,
        poll.LastSyncedAt,
        poll.CreatedAt,
        poll.UpdatedAt,
        latestAttempt is null
            ? null
            : new PollAttemptSummaryDto(
                latestAttempt.Id,
                latestAttempt.StartedAt,
                latestAttempt.CompletedAt,
                latestAttempt.Status,
                latestAttempt.SlotsEvaluated,
                latestAttempt.SlotsMarkedAvailable,
                latestAttempt.SlotsMarkedMaybe,
                latestAttempt.ErrorCode,
                latestAttempt.ErrorMessage));
}
