using MeetMesh.Core.Entities;
using NodaTime;

namespace MeetMesh.Core.Calendar;

public sealed record SubscribedCalendarDto(
    Guid Id,
    string Name,
    string FeedUrl,
    bool IsEnabled,
    Instant? LastSyncedAt,
    int LastEventCount,
    string? LastError,
    Instant CreatedAt);

public sealed record CalendarConnectionSummary(
    bool IsConnected,
    string? GoogleEmail,
    Instant? ConnectedAt,
    IReadOnlyList<MonitoredCalendarDto> Calendars,
    IReadOnlyList<SubscribedCalendarDto> Subscriptions);

public sealed record MonitoredCalendarDto(
    Guid Id,
    string GoogleCalendarId,
    string Summary,
    bool IsPrimary,
    bool IsEnabled,
    string? WebhookChannelId,
    Instant? WebhookExpiresAt);

public interface ICalendarProvider
{
    Uri BuildAuthorizationUrl(string state, Uri redirectUri);

    Task<UserConnection> CompleteAuthorizationAsync(
        Guid userId,
        string code,
        Uri redirectUri,
        Uri? webhookCallbackUrl,
        CancellationToken ct = default);

    Task<IReadOnlyList<MonitoredCalendar>> RefreshCalendarListAsync(
        Guid userId,
        CancellationToken ct = default);

    Task<IReadOnlyList<MonitoredCalendar>> UpdateCalendarSelectionAsync(
        Guid userId,
        IReadOnlyCollection<string> enabledCalendarIds,
        Uri? webhookCallbackUrl,
        CancellationToken ct = default);

    Task<int> RenewExpiringWatchesAsync(
        Guid? userId,
        Uri? webhookCallbackUrl,
        Duration renewBeforeExpiry,
        CancellationToken ct = default);

    Task DisconnectAsync(Guid userId, CancellationToken ct = default);

    Task<IReadOnlyList<Interval>> GetBusyIntervalsAsync(
        Guid userId,
        Interval window,
        CancellationToken ct = default);
}
