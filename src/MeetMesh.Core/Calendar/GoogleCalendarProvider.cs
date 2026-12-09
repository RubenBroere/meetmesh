using System.Security.Cryptography;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Calendar.v3;
using Google.Apis.Calendar.v3.Data;
using Google.Apis.Services;
using MeetMesh.Core.Data;
using MeetMesh.Core.Entities;
using MeetMesh.Core.Options;
using MeetMesh.Core.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NodaTime;

namespace MeetMesh.Core.Calendar;

public sealed class GoogleCalendarProvider(
    MeetMeshDbContext db,
    ITokenProtector tokenProtector,
    IOptions<GoogleOAuthOptions> googleOptions,
    IClock clock,
    ILogger<GoogleCalendarProvider> logger) : ICalendarProvider
{
    private static readonly string[] Scopes =
    [
        "openid",
        "email",
        CalendarService.Scope.CalendarReadonly,
        CalendarService.Scope.CalendarEvents
    ];

    public bool IsMock => false;

    public Uri BuildAuthorizationUrl(string state, Uri redirectUri)
    {
        var opts = googleOptions.Value;
        if (string.IsNullOrWhiteSpace(opts.ClientId) || string.IsNullOrWhiteSpace(opts.ClientSecret))
        {
            throw new InvalidOperationException(
                "Google OAuth credentials (Google:ClientId and Google:ClientSecret) are not configured.");
        }

        var query = new Dictionary<string, string>
        {
            ["client_id"] = opts.ClientId,
            ["redirect_uri"] = redirectUri.ToString(),
            ["response_type"] = "code",
            ["scope"] = string.Join(' ', Scopes),
            ["access_type"] = "offline",
            ["prompt"] = "consent",
            ["include_granted_scopes"] = "true",
            ["state"] = state
        };

        var qs = string.Join("&", query.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        return new Uri($"https://accounts.google.com/o/oauth2/v2/auth?{qs}");
    }

    public async Task<UserConnection> CompleteAuthorizationAsync(
        Guid userId,
        string code,
        Uri redirectUri,
        Uri? webhookCallbackUrl,
        CancellationToken ct = default)
    {
        using var flow = CreateFlow();
        var token = await flow.ExchangeCodeForTokenAsync(userId.ToString(), code, redirectUri.ToString(), ct);
        var now = clock.GetCurrentInstant();

        var existing = await db.UserConnections
            .Include(c => c.MonitoredCalendars)
            .FirstOrDefaultAsync(c => c.UserId == userId, ct);

        var refreshToken = !string.IsNullOrWhiteSpace(token.RefreshToken)
            ? token.RefreshToken
            : existing is not null
                ? tokenProtector.Unprotect(existing.EncryptedRefreshToken)
                : throw new InvalidOperationException("Google did not return a refresh token. Ensure prompt=consent is enabled.");

        var credential = new UserCredential(flow, userId.ToString(), token);
        using var service = CreateCalendarService(credential);

        var calendarList = await service.CalendarList.List().ExecuteAsync(ct);
        var primaryCal = calendarList.Items?.FirstOrDefault(i => i.Primary == true);
        var googleEmail = primaryCal?.Id ?? (await db.Users.Where(u => u.Id == userId).Select(u => u.Email).FirstAsync(ct));

        if (existing is null)
        {
            existing = new UserConnection
            {
                UserId = userId,
                GoogleEmail = googleEmail,
                EncryptedRefreshToken = tokenProtector.Protect(refreshToken),
                EncryptedAccessToken = string.IsNullOrEmpty(token.AccessToken) ? null : tokenProtector.Protect(token.AccessToken),
                AccessTokenExpiresAt = token.ExpiresInSeconds.HasValue
                    ? now + Duration.FromSeconds(token.ExpiresInSeconds.Value)
                    : null,
                ConnectedAt = now,
                UpdatedAt = now
            };
            db.UserConnections.Add(existing);
        }
        else
        {
            existing.GoogleEmail = googleEmail;
            existing.EncryptedRefreshToken = tokenProtector.Protect(refreshToken);
            existing.EncryptedAccessToken = string.IsNullOrEmpty(token.AccessToken) ? null : tokenProtector.Protect(token.AccessToken);
            existing.AccessTokenExpiresAt = token.ExpiresInSeconds.HasValue
                ? now + Duration.FromSeconds(token.ExpiresInSeconds.Value)
                : null;
            existing.UpdatedAt = now;
        }

        UpsertMonitoredCalendars(existing, calendarList.Items ?? []);
        await db.SaveChangesAsync(ct);

        if (webhookCallbackUrl is not null && webhookCallbackUrl.Scheme == Uri.UriSchemeHttps)
        {
            await EnsureWatchesForConnectionAsync(service, existing, webhookCallbackUrl, ct);
            await db.SaveChangesAsync(ct);
        }
        else
        {
            logger.LogInformation(
                "Skipping Google push webhook registration for user {UserId}: callback URL ({Url}) is not HTTPS.",
                userId, webhookCallbackUrl);
        }

        return existing;
    }

    public async Task<IReadOnlyList<MonitoredCalendar>> RefreshCalendarListAsync(Guid userId, CancellationToken ct = default)
    {
        var connection = await db.UserConnections
            .Include(c => c.MonitoredCalendars)
            .FirstOrDefaultAsync(c => c.UserId == userId, ct)
            ?? throw new InvalidOperationException("Google Calendar is not connected.");

        using var service = await CreateAuthorizedServiceAsync(connection, ct);
        var list = await service.CalendarList.List().ExecuteAsync(ct);
        UpsertMonitoredCalendars(connection, list.Items ?? []);
        await db.SaveChangesAsync(ct);

        return connection.MonitoredCalendars.OrderByDescending(c => c.IsPrimary).ThenBy(c => c.Summary).ToList();
    }

    public async Task<IReadOnlyList<MonitoredCalendar>> UpdateCalendarSelectionAsync(
        Guid userId,
        IReadOnlyCollection<string> enabledCalendarIds,
        Uri? webhookCallbackUrl,
        CancellationToken ct = default)
    {
        var connection = await db.UserConnections
            .Include(c => c.MonitoredCalendars)
            .FirstOrDefaultAsync(c => c.UserId == userId, ct)
            ?? throw new InvalidOperationException("Google Calendar is not connected.");

        var enabledSet = new HashSet<string>(enabledCalendarIds, StringComparer.OrdinalIgnoreCase);
        using var service = await CreateAuthorizedServiceAsync(connection, ct);

        foreach (var cal in connection.MonitoredCalendars)
        {
            var shouldEnable = enabledSet.Contains(cal.GoogleCalendarId);
            if (!shouldEnable && cal.WebhookChannelId is not null && cal.WebhookResourceId is not null)
            {
                await TryStopWatchAsync(service, cal, ct);
            }

            cal.IsEnabled = shouldEnable;
        }

        if (webhookCallbackUrl is not null && webhookCallbackUrl.Scheme == Uri.UriSchemeHttps)
        {
            await EnsureWatchesForConnectionAsync(service, connection, webhookCallbackUrl, ct);
        }

        await db.SaveChangesAsync(ct);
        return connection.MonitoredCalendars.OrderByDescending(c => c.IsPrimary).ThenBy(c => c.Summary).ToList();
    }

    public async Task<int> RenewExpiringWatchesAsync(
        Guid? userId,
        Uri? webhookCallbackUrl,
        Duration renewBeforeExpiry,
        CancellationToken ct = default)
    {
        if (webhookCallbackUrl is null || webhookCallbackUrl.Scheme != Uri.UriSchemeHttps)
        {
            return 0;
        }

        var threshold = clock.GetCurrentInstant() + renewBeforeExpiry;
        var query = db.UserConnections
            .Include(c => c.MonitoredCalendars)
            .AsQueryable();

        if (userId.HasValue)
        {
            query = query.Where(c => c.UserId == userId.Value);
        }

        var connections = await query.ToListAsync(ct);
        var renewed = 0;

        foreach (var connection in connections)
        {
            var needsRenewal = connection.MonitoredCalendars
                .Where(c => c.IsEnabled && (c.WebhookExpiresAt is null || c.WebhookExpiresAt <= threshold))
                .ToList();

            if (needsRenewal.Count == 0)
            {
                continue;
            }

            try
            {
                using var service = await CreateAuthorizedServiceAsync(connection, ct);
                foreach (var cal in needsRenewal)
                {
                    if (cal.WebhookChannelId is not null && cal.WebhookResourceId is not null)
                    {
                        await TryStopWatchAsync(service, cal, ct);
                    }

                    await RegisterWatchAsync(service, cal, webhookCallbackUrl, ct);
                    renewed++;
                }

                await db.SaveChangesAsync(ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to renew Google Calendar watch channels for user {UserId}", connection.UserId);
            }
        }

        return renewed;
    }

    public async Task DisconnectAsync(Guid userId, CancellationToken ct = default)
    {
        var connection = await db.UserConnections
            .Include(c => c.MonitoredCalendars)
            .FirstOrDefaultAsync(c => c.UserId == userId, ct);

        if (connection is null)
        {
            return;
        }

        try
        {
            using var service = await CreateAuthorizedServiceAsync(connection, ct);
            foreach (var cal in connection.MonitoredCalendars.Where(c => c.WebhookChannelId is not null))
            {
                await TryStopWatchAsync(service, cal, ct);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not stop existing Google watch channels while disconnecting user {UserId}", userId);
        }

        db.UserConnections.Remove(connection);
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<Interval>> GetBusyIntervalsAsync(
        Guid userId,
        Interval window,
        CancellationToken ct = default)
    {
        var connection = await db.UserConnections
            .Include(c => c.MonitoredCalendars)
            .FirstOrDefaultAsync(c => c.UserId == userId, ct)
            ?? throw new InvalidOperationException("Google Calendar is not connected.");

        var enabledIds = connection.MonitoredCalendars
            .Where(c => c.IsEnabled)
            .Select(c => c.GoogleCalendarId)
            .ToList();

        var results = new List<Interval>();

        if (enabledIds.Count > 0)
        {
            using var service = await CreateAuthorizedServiceAsync(connection, ct);
            var request = new FreeBusyRequest
            {
                TimeMinDateTimeOffset = window.Start.ToDateTimeOffset(),
                TimeMaxDateTimeOffset = window.End.ToDateTimeOffset(),
                TimeZone = "UTC",
                Items = enabledIds.Select(id => new FreeBusyRequestItem { Id = id }).ToList()
            };

            var response = await service.Freebusy.Query(request).ExecuteAsync(ct);
            if (response.Calendars is not null)
            {
                foreach (var entry in response.Calendars.Values)
                {
                    if (entry.Busy is null) continue;
                    foreach (var period in entry.Busy)
                    {
                        if (period.StartDateTimeOffset.HasValue && period.EndDateTimeOffset.HasValue)
                        {
                            var start = Instant.FromDateTimeOffset(period.StartDateTimeOffset.Value);
                            var end = Instant.FromDateTimeOffset(period.EndDateTimeOffset.Value);
                            if (end > start)
                            {
                                results.Add(new Interval(start, end));
                            }
                        }
                    }
                }
            }
        }

        // Also include confirmed local MeetMesh bookings (Phase 3 ready)
        var localBookings = await db.Bookings
            .AsNoTracking()
            .Where(b => b.UserId == userId && b.Status == BookingStatus.Confirmed)
            .Select(b => b.TimeSlot)
            .ToListAsync(ct);

        results.AddRange(localBookings.Where(slot => slot.Start < window.End && window.Start < slot.End));
        return results;
    }

    private GoogleAuthorizationCodeFlow CreateFlow()
    {
        var opts = googleOptions.Value;
        return new GoogleAuthorizationCodeFlow(new GoogleAuthorizationCodeFlow.Initializer
        {
            ClientSecrets = new ClientSecrets
            {
                ClientId = opts.ClientId,
                ClientSecret = opts.ClientSecret
            },
            Scopes = Scopes
        });
    }

    private static CalendarService CreateCalendarService(UserCredential credential)
    {
        return new CalendarService(new BaseClientService.Initializer
        {
            HttpClientInitializer = credential,
            ApplicationName = "MeetMesh"
        });
    }

    private async Task<CalendarService> CreateAuthorizedServiceAsync(UserConnection connection, CancellationToken ct)
    {
        var flow = CreateFlow();
        var refreshToken = tokenProtector.Unprotect(connection.EncryptedRefreshToken);
        var accessToken = string.IsNullOrEmpty(connection.EncryptedAccessToken)
            ? null
            : tokenProtector.Unprotect(connection.EncryptedAccessToken);

        var now = clock.GetCurrentInstant();
        var expiresIn = connection.AccessTokenExpiresAt.HasValue
            ? (long?)(connection.AccessTokenExpiresAt.Value - now).TotalSeconds
            : null;

        var token = new TokenResponse
        {
            RefreshToken = refreshToken,
            AccessToken = accessToken,
            ExpiresInSeconds = expiresIn
        };

        if (string.IsNullOrEmpty(accessToken) || !expiresIn.HasValue || expiresIn.Value < 120)
        {
            token = await flow.RefreshTokenAsync(connection.UserId.ToString(), refreshToken, ct);
            connection.EncryptedAccessToken = tokenProtector.Protect(token.AccessToken);
            connection.AccessTokenExpiresAt = token.ExpiresInSeconds.HasValue
                ? now + Duration.FromSeconds(token.ExpiresInSeconds.Value)
                : now + Duration.FromMinutes(55);
            connection.UpdatedAt = now;
            await db.SaveChangesAsync(ct);
        }

        var credential = new UserCredential(flow, connection.UserId.ToString(), token);
        return CreateCalendarService(credential);
    }

    private static void UpsertMonitoredCalendars(UserConnection connection, IList<CalendarListEntry> entries)
    {
        var existingById = connection.MonitoredCalendars.ToDictionary(c => c.GoogleCalendarId, StringComparer.OrdinalIgnoreCase);
        var hasAnyExisting = connection.MonitoredCalendars.Count > 0;

        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Id) || entry.Hidden == true || entry.Deleted == true)
            {
                continue;
            }

            var isPrimary = entry.Primary == true;
            var summary = string.IsNullOrWhiteSpace(entry.SummaryOverride)
                ? (entry.Summary ?? entry.Id)
                : entry.SummaryOverride;

            if (existingById.TryGetValue(entry.Id, out var existing))
            {
                existing.Summary = summary;
                existing.IsPrimary = isPrimary;
            }
            else
            {
                connection.MonitoredCalendars.Add(new MonitoredCalendar
                {
                    UserConnection = connection,
                    GoogleCalendarId = entry.Id,
                    Summary = summary,
                    IsPrimary = isPrimary,
                    IsEnabled = !hasAnyExisting && isPrimary
                });
            }
        }
    }

    private async Task EnsureWatchesForConnectionAsync(
        CalendarService service,
        UserConnection connection,
        Uri webhookCallbackUrl,
        CancellationToken ct)
    {
        var now = clock.GetCurrentInstant();
        foreach (var cal in connection.MonitoredCalendars.Where(c => c.IsEnabled))
        {
            if (cal.WebhookChannelId is not null && cal.WebhookExpiresAt > now + Duration.FromHours(12))
            {
                continue;
            }

            await RegisterWatchAsync(service, cal, webhookCallbackUrl, ct);
        }
    }

    private async Task RegisterWatchAsync(
        CalendarService service,
        MonitoredCalendar cal,
        Uri webhookCallbackUrl,
        CancellationToken ct)
    {
        var channelId = Guid.NewGuid().ToString("N");
        var channelToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

        var channel = new Channel
        {
            Id = channelId,
            Type = "web_hook",
            Address = webhookCallbackUrl.ToString(),
            Token = channelToken
        };

        var response = await service.Events.Watch(channel, cal.GoogleCalendarId).ExecuteAsync(ct);
        cal.WebhookChannelId = response.Id ?? channelId;
        cal.WebhookResourceId = response.ResourceId;
        cal.WebhookChannelToken = channelToken;
        cal.WebhookExpiresAt = response.Expiration.HasValue
            ? Instant.FromUnixTimeMilliseconds(response.Expiration.Value)
            : clock.GetCurrentInstant() + Duration.FromDays(6);
    }

    private async Task TryStopWatchAsync(CalendarService service, MonitoredCalendar cal, CancellationToken ct)
    {
        try
        {
            await service.Channels.Stop(new Channel
            {
                Id = cal.WebhookChannelId,
                ResourceId = cal.WebhookResourceId
            }).ExecuteAsync(ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to stop Google Calendar channel {ChannelId}", cal.WebhookChannelId);
        }
        finally
        {
            cal.WebhookChannelId = null;
            cal.WebhookResourceId = null;
            cal.WebhookChannelToken = null;
            cal.WebhookExpiresAt = null;
        }
    }
}
