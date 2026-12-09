using MeetMesh.Core.Availability;
using MeetMesh.Core.Entities;
using NodaTime;

namespace MeetMesh.SyncWorker.Connectors;

public sealed class MockPollConnector(
    PollProvider provider,
    IAvailabilityEngine availabilityEngine,
    IClock clock) : IPollConnector
{
    public PollProvider Provider => provider;

    public async Task<PollSyncResult> SyncAsync(PollSyncContext context, CancellationToken ct = default)
    {
        var url = context.Poll.PollUrl;

        // Deterministic dev/test failure triggers
        if (url.Contains("simulate-error", StringComparison.OrdinalIgnoreCase))
        {
            return PollSyncResult.Failure(
                Provider == PollProvider.Datumprikker
                    ? PollSyncErrorCode.SelectorMismatch
                    : PollSyncErrorCode.SchemaChanged,
                Provider == PollProvider.Datumprikker
                    ? "Simulated Datumprikker DOM selector change: could not locate candidate date/time nodes."
                    : "Simulated LettuceMeet GraphQL schema mismatch: field 'pollResponses' changed.",
                transient: false);
        }

        if (url.Contains("simulate-captcha", StringComparison.OrdinalIgnoreCase))
        {
            return PollSyncResult.ActionRequired(
                PollSyncErrorCode.AntiBotChallenge,
                "Simulated anti-bot / CAPTCHA verification challenge. Manual update or retry required.");
        }

        var now = clock.GetCurrentInstant();
        if (url.Contains("simulate-expired", StringComparison.OrdinalIgnoreCase))
        {
            var pastEnd = now - Duration.FromDays(1);
            return PollSyncResult.Archived(
                title: $"{Provider} Poll ({context.Poll.ExternalPollId})",
                latestEnd: pastEnd,
                reason: "All candidate dates are in the past (simulated expired poll).");
        }

        // Build realistic multi-day candidate slots (next 3 days, 09:00–17:00 UTC in 1h blocks + one evening slot 19:00–20:00)
        var baseDate = now.InUtc().Date.PlusDays(1);
        var candidates = new List<Interval>();
        for (var dayOffset = 0; dayOffset < 3; dayOffset++)
        {
            var d = baseDate.PlusDays(dayOffset);
            for (var hour = 9; hour < 17; hour++)
            {
                var start = d.At(new LocalTime(hour, 0)).InUtc().ToInstant();
                candidates.Add(new Interval(start, start + Duration.FromHours(1)));
            }

            // Evening slot to exercise RespectWorkingHours toggle
            var eveningStart = d.At(new LocalTime(19, 0)).InUtc().ToInstant();
            candidates.Add(new Interval(eveningStart, eveningStart + Duration.FromHours(1)));
        }

        var window = new Interval(candidates.Min(c => c.Start) - Duration.FromHours(1), candidates.Max(c => c.End) + Duration.FromHours(1));
        var busyIntervals = await context.FetchBusyIntervalsAsync(window, ct);

        var evaluations = availabilityEngine.EvaluateCandidateSlots(
            candidates,
            busyIntervals,
            context.Settings,
            context.Poll.RespectWorkingHours);

        var available = evaluations.Count(e => e.Status == SlotEvaluationStatus.Available);
        var maybe = Provider == PollProvider.Datumprikker && context.Poll.MarkBufferOverlapAsMaybe
            ? evaluations.Count(e => e.Status == SlotEvaluationStatus.BufferConflict)
            : 0;

        return PollSyncResult.Success(
            evaluated: evaluations.Count,
            available: available,
            maybe: maybe,
            title: context.Poll.Title ?? $"{Provider} Poll ({context.Poll.ExternalPollId})",
            responseId: context.Poll.ExternalResponseId ?? $"mock-resp-{context.Poll.ExternalPollId}",
            latestEnd: candidates.Max(c => c.End));
    }
}
