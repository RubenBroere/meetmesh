using System.Net;
using System.Net.Sockets;

namespace MeetMesh.Core.Security;

public static class OutboundUrlValidator
{
    public static string NormalizeCalendarFeedUrl(string rawUrl)
    {
        var trimmed = rawUrl.Trim();
        if (trimmed.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase))
        {
            return "https://" + trimmed["webcal://".Length..];
        }

        if (trimmed.StartsWith("webcals://", StringComparison.OrdinalIgnoreCase))
        {
            return "https://" + trimmed["webcals://".Length..];
        }

        return trimmed;
    }

    public static async Task<(bool IsValid, Uri? NormalizedUri, string? Error)> ValidateOutboundUrlAsync(
        string? rawUrl,
        bool allowPrivateAndHttp,
        bool normalizeWebcal = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return (false, null, "URL is required.");
        }

        var candidate = normalizeWebcal ? NormalizeCalendarFeedUrl(rawUrl) : rawUrl.Trim();
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
        {
            return (false, null, "URL must be a valid absolute URL.");
        }

        if (!allowPrivateAndHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return (false, null, "URL must use HTTPS (or webcal://).");
        }

        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
        {
            return (false, null, "URL must use http, https, or webcal.");
        }

        if (!allowPrivateAndHttp)
        {
            if (uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                return (false, null, "URL cannot point to localhost or loopback addresses.");
            }

            try
            {
                var addresses = await Dns.GetHostAddressesAsync(uri.Host, ct);
                if (addresses.Length == 0)
                {
                    return (false, null, $"Could not resolve hostname '{uri.Host}'.");
                }

                foreach (var addr in addresses)
                {
                    if (IsRestrictedAddress(addr))
                    {
                        return (false, null, "URL resolves to a private, link-local, or loopback IP address.");
                    }
                }
            }
            catch (SocketException)
            {
                return (false, null, $"Could not resolve hostname '{uri.Host}'.");
            }
        }

        return (true, uri, null);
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
            return bytes[0] == 10 ||
                   (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                   (bytes[0] == 192 && bytes[1] == 168) ||
                   (bytes[0] == 169 && bytes[1] == 254) ||
                   bytes[0] == 127 ||
                   bytes[0] == 0 ||
                   (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127);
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
            if ((bytes[0] & 0xFE) == 0xFC)
            {
                return true;
            }
        }

        return false;
    }
}
