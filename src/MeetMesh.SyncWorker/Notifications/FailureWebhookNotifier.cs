using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using MeetMesh.Core.Entities;
using MeetMesh.Core.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NodaTime;
using NodaTime.Text;

namespace MeetMesh.SyncWorker.Notifications;

public interface IFailureWebhookNotifier
{
    Task<(bool IsValid, string? Error)> ValidateWebhookUrlAsync(string? url, CancellationToken ct = default);

    Task NotifyPollFailureAsync(
        string webhookUrl,
        SyncedPoll poll,
        PollSyncErrorCode errorCode,
        string errorMessage,
        CancellationToken ct = default);

    Task<(bool Success, string Message)> SendTestNotificationAsync(
        string webhookUrl,
        string userEmail,
        CancellationToken ct = default);
}

public sealed class FailureWebhookNotifier(
    HttpClient httpClient,
    IOptions<MeetMeshOptions> options,
    IClock clock,
    ILogger<FailureWebhookNotifier> logger) : IFailureWebhookNotifier
{
    public async Task<(bool IsValid, string? Error)> ValidateWebhookUrlAsync(string? url, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return (true, null);
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return (false, "Webhook URL must be a valid absolute URL.");
        }

        var allowPrivate = options.Value.AllowPrivateFailureWebhooks;
        if (!allowPrivate && uri.Scheme != Uri.UriSchemeHttps)
        {
            return (false, "Webhook URL must use HTTPS.");
        }

        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
        {
            return (false, "Webhook URL must use http or https.");
        }

        if (!allowPrivate)
        {
            if (uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                return (false, "Webhook URL cannot point to localhost or loopback addresses.");
            }

            try
            {
                var addresses = await Dns.GetHostAddressesAsync(uri.Host, ct);
                if (addresses.Length == 0)
                {
                    return (false, $"Could not resolve hostname '{uri.Host}'.");
                }

                foreach (var addr in addresses)
                {
                    if (IsRestrictedAddress(addr))
                    {
                        return (false, "Webhook URL resolves to a private, link-local, or loopback IP address.");
                    }
                }
            }
            catch (SocketException)
            {
                return (false, $"Could not resolve hostname '{uri.Host}'.");
            }
        }

        return (true, null);
    }

    public async Task NotifyPollFailureAsync(
        string webhookUrl,
        SyncedPoll poll,
        PollSyncErrorCode errorCode,
        string errorMessage,
        CancellationToken ct = default)
    {
        var (isValid, reason) = await ValidateWebhookUrlAsync(webhookUrl, ct);
        if (!isValid)
        {
            logger.LogWarning("Skipping failure webhook dispatch for poll {PollId}: {Reason}", poll.Id, reason);
            return;
        }

        var summary = $"[MeetMesh] {poll.Provider} poll sync {poll.SyncStatus}: {poll.Title ?? poll.ExternalPollId} ({errorCode}) — {errorMessage}";
        var payload = new
        {
            title = $"MeetMesh Sync Alert ({poll.Provider})",
            content = summary, // Discord compatible
            text = summary,    // Slack compatible
            message = summary, // ntfy / generic compatible
            pollId = poll.Id,
            provider = poll.Provider.ToString(),
            pollUrl = poll.PollUrl,
            status = poll.SyncStatus.ToString(),
            errorCode = errorCode.ToString(),
            errorMessage,
            occurredAt = InstantPattern.ExtendedIso.Format(clock.GetCurrentInstant())
        };

        try
        {
            using var response = await httpClient.PostAsJsonAsync(webhookUrl, payload, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Failure webhook returned HTTP {StatusCode} for poll {PollId}",
                    (int)response.StatusCode, poll.Id);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to dispatch failure webhook notification for poll {PollId}", poll.Id);
        }
    }

    public async Task<(bool Success, string Message)> SendTestNotificationAsync(
        string webhookUrl,
        string userEmail,
        CancellationToken ct = default)
    {
        var (isValid, error) = await ValidateWebhookUrlAsync(webhookUrl, ct);
        if (!isValid)
        {
            return (false, error ?? "Invalid webhook URL.");
        }

        var summary = $"[MeetMesh] Test alert for {userEmail}. Your failure notification webhook is configured correctly.";
        var payload = new
        {
            title = "MeetMesh Test Alert",
            content = summary,
            text = summary,
            message = summary,
            occurredAt = InstantPattern.ExtendedIso.Format(clock.GetCurrentInstant())
        };

        try
        {
            using var response = await httpClient.PostAsJsonAsync(webhookUrl, payload, ct);
            return response.IsSuccessStatusCode
                ? (true, $"Webhook accepted test alert (HTTP {(int)response.StatusCode}).")
                : (false, $"Webhook endpoint responded with HTTP {(int)response.StatusCode}.");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to reach webhook endpoint: {ex.Message}");
        }
    }

    public static bool IsRestrictedAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            return bytes[0] == 10 ||                                           // 10.0.0.0/8
                   (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||    // 172.16.0.0/12
                   (bytes[0] == 192 && bytes[1] == 168) ||                     // 192.168.0.0/16
                   (bytes[0] == 169 && bytes[1] == 254) ||                     // 169.254.0.0/16 (cloud metadata)
                   bytes[0] == 127 ||                                          // 127.0.0.0/8
                   bytes[0] == 0 ||                                            // 0.0.0.0/8
                   (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127);     // 100.64.0.0/10 CGNAT
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv4MappedToIPv6)
            {
                return IsRestrictedAddress(address.MapToIPv4());
            }

            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
            {
                return true;
            }

            var bytes = address.GetAddressBytes();
            // fc00::/7 Unique Local Addresses
            if ((bytes[0] & 0xFE) == 0xFC)
            {
                return true;
            }
        }

        return false;
    }
}
