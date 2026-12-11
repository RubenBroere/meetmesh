using System.Text.RegularExpressions;
using MeetMesh.Core.Entities;

namespace MeetMesh.Core.Polls;

public sealed record ParsedPollUrl(
    PollProvider Provider,
    string NormalizedUrl,
    string ExternalPollId);

public static partial class PollUrlParser
{
    [GeneratedRegex(@"^/(?:l|event)/([A-Za-z0-9_-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex LettuceMeetPathRegex();

    [GeneratedRegex(@"^/(?:p|afspraak|event|poll)/([A-Za-z0-9_-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex DatumprikkerPathRegex();

    [GeneratedRegex(@"^/e/([A-Za-z0-9_-]+)(?:/responded)?$", RegexOptions.IgnoreCase)]
    private static partial Regex TimefulPathRegex();

    public static bool TryParse(string rawUrl, out ParsedPollUrl? parsed, out string? error)
    {
        parsed = null;
        error = null;

        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            error = "Poll URL is required.";
            return false;
        }

        var trimmed = rawUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            error = "Poll URL must be a valid http(s) URL.";
            return false;
        }

        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath.TrimEnd('/');

        if (host is "lettucemeet.com" or "www.lettucemeet.com")
        {
            var match = LettuceMeetPathRegex().Match(path);
            if (!match.Success)
            {
                error = "Could not extract a LettuceMeet poll ID from the URL (expected /l/<id>).";
                return false;
            }

            var pollId = match.Groups[1].Value;
            parsed = new ParsedPollUrl(PollProvider.LettuceMeet, uri.ToString(), pollId);
            return true;
        }

        if (host is "datumprikker.nl" or "www.datumprikker.nl" or "datumprikker.com" or "www.datumprikker.com")
        {
            var match = DatumprikkerPathRegex().Match(path);
            string pollId;
            if (match.Success)
            {
                pollId = match.Groups[1].Value;
            }
            else
            {
                var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length == 0)
                {
                    error = "Could not extract a Datumprikker poll identifier from the URL.";
                    return false;
                }

                pollId = segments[^1];
            }

            parsed = new ParsedPollUrl(PollProvider.Datumprikker, uri.ToString(), pollId);
            return true;
        }

        if (host is "timeful.app" or "www.timeful.app" or "schej.it" or "www.schej.it")
        {
            var match = TimefulPathRegex().Match(path);
            if (!match.Success)
            {
                if (path.StartsWith("/g/", StringComparison.OrdinalIgnoreCase))
                {
                    error = "Timeful availability groups (/g/) are not supported. Paste an event poll URL (/e/<id>).";
                }
                else if (path.StartsWith("/s/", StringComparison.OrdinalIgnoreCase))
                {
                    error = "Timeful sign-up forms (/s/) are not supported. Paste an event poll URL (/e/<id>).";
                }
                else
                {
                    error = "Could not extract a Timeful poll ID from the URL (expected /e/<id>).";
                }

                return false;
            }

            var pollId = match.Groups[1].Value;
            parsed = new ParsedPollUrl(PollProvider.Timeful, uri.ToString(), pollId);
            return true;
        }

        error = "Unsupported poll provider. Paste a LettuceMeet (lettucemeet.com), Datumprikker (datumprikker.nl), or Timeful (timeful.app) URL.";
        return false;
    }
}
