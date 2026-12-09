using MeetMesh.Core.Entities;
using NodaTime;

namespace MeetMesh.SyncWorker.Connectors;

public sealed record PollSyncContext(
    SyncedPoll Poll,
    UserSettings Settings,
    string? DecryptedProviderToken,
    Func<Interval, CancellationToken, Task<IReadOnlyList<Interval>>> FetchBusyIntervalsAsync);

public sealed record PollSyncResult(
    PollSyncStatus Status,
    int SlotsEvaluated = 0,
    int SlotsMarkedAvailable = 0,
    int SlotsMarkedMaybe = 0,
    string? PollTitle = null,
    string? ExternalResponseId = null,
    Instant? LatestCandidateEndAt = null,
    PollSyncErrorCode ErrorCode = PollSyncErrorCode.None,
    string? ErrorMessage = null,
    bool IsTransientFailure = false)
{
    public static PollSyncResult Success(
        int evaluated,
        int available,
        int maybe = 0,
        string? title = null,
        string? responseId = null,
        Instant? latestEnd = null) =>
        new(PollSyncStatus.Synced, evaluated, available, maybe, title, responseId, latestEnd);

    public static PollSyncResult Archived(string? title = null, Instant? latestEnd = null, string? reason = null) =>
        new(PollSyncStatus.Archived, PollTitle: title, LatestCandidateEndAt: latestEnd, ErrorMessage: reason);

    public static PollSyncResult Failure(
        PollSyncErrorCode code,
        string message,
        bool transient = false) =>
        new(PollSyncStatus.Failed, ErrorCode: code, ErrorMessage: message, IsTransientFailure: transient);

    public static PollSyncResult ActionRequired(PollSyncErrorCode code, string message) =>
        new(PollSyncStatus.ActionRequired, ErrorCode: code, ErrorMessage: message, IsTransientFailure: false);
}

public interface IPollConnector
{
    PollProvider Provider { get; }
    Task<PollSyncResult> SyncAsync(PollSyncContext context, CancellationToken ct = default);
}
