using System.Text;
using MeetMesh.Core.Data;
using MeetMesh.Core.Entities;
using MeetMesh.Core.Options;
using MeetMesh.Core.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NodaTime;

namespace MeetMesh.Core.Calendar;

public interface ISubscribedCalendarService
{
    Task<SubscribedCalendar> SubscribeAsync(
        Guid userId,
        string name,
        string rawFeedUrl,
        CancellationToken ct = default);

    Task<SubscribedCalendar> RefreshAsync(
        Guid userId,
        Guid subscriptionId,
        CancellationToken ct = default);

    Task<IReadOnlyList<Interval>> GetBusyIntervalsAsync(
        Guid userId,
        Interval window,
        string fallbackTimeZoneId,
        CancellationToken ct = default);
}

public sealed class SubscribedCalendarService(
    MeetMeshDbContext db,
    HttpClient httpClient,
    IOptions<MeetMeshOptions> options,
    IClock clock,
    ILogger<SubscribedCalendarService> logger) : ISubscribedCalendarService
{
    private const int MaxFeedBytes = 5 * 1024 * 1024; // 5 MB safety limit

    public async Task<SubscribedCalendar> SubscribeAsync(
        Guid userId,
        string name,
        string rawFeedUrl,
        CancellationToken ct = default)
    {
        var (isValid, normalizedUri, error) = await OutboundUrlValidator.ValidateOutboundUrlAsync(
            rawFeedUrl,
            allowPrivateAndHttp: options.Value.AllowPrivateCalendarFeeds,
            normalizeWebcal: true,
            ct);

        if (!isValid || normalizedUri is null)
        {
            throw new ArgumentException(error ?? "Invalid calendar feed URL.");
        }

        var normalizedUrl = normalizedUri.ToString();
        var exists = await db.SubscribedCalendars.AnyAsync(
            s => s.UserId == userId && s.FeedUrl == normalizedUrl,
            ct);

        if (exists)
        {
            throw new InvalidOperationException("You are already subscribed to this calendar URL.");
        }

        // Fetch and validate immediately so broken URLs fail fast with a clear message
        var (icsContent, etag, lastModified) = await FetchIcsContentAsync(normalizedUri, ct);
        var now = clock.GetCurrentInstant();
        var probeWindow = new Interval(now - Duration.FromDays(1), now + Duration.FromDays(30));
        var parsed = IcsCalendarParser.ParseBusyIntervals(icsContent, probeWindow);

        var subscription = new SubscribedCalendar
        {
            UserId = userId,
            Name = string.IsNullOrWhiteSpace(name) ? normalizedUri.Host : name.Trim(),
            FeedUrl = normalizedUrl,
            IsEnabled = true,
            ETag = etag,
            LastModifiedHeader = lastModified,
            LastSyncedAt = now,
            LastEventCount = parsed.TotalEventsInFeed,
            LastError = null,
            CreatedAt = now,
            UpdatedAt = now
        };

        db.SubscribedCalendars.Add(subscription);
        await db.SaveChangesAsync(ct);
        return subscription;
    }

    public async Task<SubscribedCalendar> RefreshAsync(
        Guid userId,
        Guid subscriptionId,
        CancellationToken ct = default)
    {
        var subscription = await db.SubscribedCalendars
            .FirstOrDefaultAsync(s => s.Id == subscriptionId && s.UserId == userId, ct)
            ?? throw new KeyNotFoundException("Subscribed calendar not found.");

        var now = clock.GetCurrentInstant();
        var probeWindow = new Interval(now - Duration.FromDays(1), now + Duration.FromDays(30));
        var userTz = await db.UserSettings
            .AsNoTracking()
            .Where(s => s.UserId == userId)
            .Select(s => s.TimeZoneId)
            .FirstOrDefaultAsync(ct) ?? "UTC";

        await FetchAndUpdateSubscriptionAsync(subscription, probeWindow, userTz, ct);
        await db.SaveChangesAsync(ct);
        return subscription;
    }

    public async Task<IReadOnlyList<Interval>> GetBusyIntervalsAsync(
        Guid userId,
        Interval window,
        string fallbackTimeZoneId,
        CancellationToken ct = default)
    {
        var subscriptions = await db.SubscribedCalendars
            .Where(s => s.UserId == userId && s.IsEnabled)
            .ToListAsync(ct);

        if (subscriptions.Count == 0)
        {
            return [];
        }

        var busyIntervals = new List<Interval>();
        foreach (var sub in subscriptions)
        {
            var intervals = await FetchAndUpdateSubscriptionAsync(sub, window, fallbackTimeZoneId, ct);
            busyIntervals.AddRange(intervals);
        }

        await db.SaveChangesAsync(ct);
        return busyIntervals;
    }

    private async Task<IReadOnlyList<Interval>> FetchAndUpdateSubscriptionAsync(
        SubscribedCalendar subscription,
        Interval window,
        string fallbackTimeZoneId,
        CancellationToken ct)
    {
        var now = clock.GetCurrentInstant();
        try
        {
            var (isValid, uri, error) = await OutboundUrlValidator.ValidateOutboundUrlAsync(
                subscription.FeedUrl,
                allowPrivateAndHttp: options.Value.AllowPrivateCalendarFeeds,
                normalizeWebcal: true,
                ct);

            if (!isValid || uri is null)
            {
                subscription.LastError = error ?? "Calendar feed URL failed validation.";
                subscription.UpdatedAt = now;
                return [];
            }

            var (icsContent, etag, lastModified) = await FetchIcsContentAsync(uri, ct);
            var parsed = IcsCalendarParser.ParseBusyIntervals(icsContent, window, fallbackTimeZoneId);

            subscription.ETag = etag;
            subscription.LastModifiedHeader = lastModified;
            subscription.LastSyncedAt = now;
            subscription.LastEventCount = parsed.TotalEventsInFeed;
            subscription.LastError = null;
            subscription.UpdatedAt = now;

            return parsed.BusyIntervals;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to fetch or parse subscribed calendar {SubscriptionId} ({Url})", subscription.Id, subscription.FeedUrl);
            subscription.LastError = Truncate(ex.Message, 500);
            subscription.UpdatedAt = now;
            return [];
        }
    }

    private async Task<(string Content, string? ETag, string? LastModified)> FetchIcsContentAsync(
        Uri feedUri,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, feedUri);
        request.Headers.UserAgent.ParseAdd("MeetMesh/1.0 (+https://meetmesh.local)");
        request.Headers.Accept.ParseAdd("text/calendar, text/plain;q=0.9, */*;q=0.1");

        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Calendar feed returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");
        }

        if (response.Content.Headers.ContentLength > MaxFeedBytes)
        {
            throw new InvalidOperationException($"Calendar feed exceeds the {MaxFeedBytes / (1024 * 1024)} MB size limit.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (ms.Length + read > MaxFeedBytes)
            {
                throw new InvalidOperationException($"Calendar feed exceeds the {MaxFeedBytes / (1024 * 1024)} MB size limit.");
            }

            ms.Write(buffer, 0, read);
        }

        var content = Encoding.UTF8.GetString(ms.ToArray());
        if (!content.Contains("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("URL did not return a valid iCalendar (.ics) document (missing BEGIN:VCALENDAR).");
        }

        var etag = response.Headers.ETag?.Tag;
        var lastModified = response.Content.Headers.LastModified?.ToString("R");
        return (content, etag, lastModified);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";
}
