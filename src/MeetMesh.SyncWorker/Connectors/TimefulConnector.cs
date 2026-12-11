using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeetMesh.Core.Availability;
using MeetMesh.Core.Entities;
using Microsoft.Extensions.Logging;
using NodaTime;
using NodaTime.Text;

namespace MeetMesh.SyncWorker.Connectors;

public sealed class TimefulConnector(
    HttpClient httpClient,
    IAvailabilityEngine availabilityEngine,
    IClock clock,
    ILogger<TimefulConnector> logger) : IPollConnector
{
    public const string ApiBaseUrl = "https://timeful.app/api";

    internal const string GuestResponseIdPrefix = "guest:";
    internal const string SessionResponseId = "session";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly LocalTimePattern WorkingTimePattern = LocalTimePattern.CreateWithInvariantCulture("HH:mm");

    public PollProvider Provider => PollProvider.Timeful;

    public async Task<PollSyncResult> SyncAsync(PollSyncContext context, CancellationToken ct = default)
    {
        try
        {
            var sessionCookie = NormalizeSessionCookie(context.DecryptedProviderToken);
            var isSessionMode = sessionCookie is not null;

            var eventData = await FetchEventAsync(context.Poll.ExternalPollId, sessionCookie, ct);
            if (eventData is null)
            {
                return PollSyncResult.Failure(
                    PollSyncErrorCode.PollNotFound,
                    $"Timeful poll '{context.Poll.ExternalPollId}' was not found or returned empty data.");
            }

            if (eventData.IsArchived == true)
            {
                return PollSyncResult.Archived(
                    eventData.Name,
                    reason: "Timeful poll has been archived.");
            }

            if (eventData.IsDeleted == true)
            {
                return PollSyncResult.Archived(
                    eventData.Name,
                    reason: "Timeful poll has been deleted.");
            }

            if (eventData.ScheduledEvent is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined })
            {
                return PollSyncResult.Archived(
                    eventData.Name,
                    reason: "Timeful poll has already been scheduled.");
            }

            if (eventData.IsSignUpForm == true)
            {
                return PollSyncResult.Failure(
                    PollSyncErrorCode.SchemaChanged,
                    "Timeful sign-up forms are not supported for availability syncing.",
                    transient: false);
            }

            if (string.Equals(eventData.Type, "group", StringComparison.OrdinalIgnoreCase))
            {
                return PollSyncResult.Failure(
                    PollSyncErrorCode.SchemaChanged,
                    "Timeful availability groups (/g/) are not supported; paste an event poll (/e/) URL.",
                    transient: false);
            }

            if (string.Equals(eventData.Type, "dow", StringComparison.OrdinalIgnoreCase))
            {
                return PollSyncResult.Failure(
                    PollSyncErrorCode.SchemaChanged,
                    "Timeful \"Days of the week\" polls are not tied to specific calendar dates and cannot be mirrored from your calendar.",
                    transient: false);
            }

            var candidates = BuildCandidates(eventData, context.Settings, context.Poll.RespectWorkingHours);
            if (candidates.Count == 0)
            {
                return PollSyncResult.Failure(
                    PollSyncErrorCode.SchemaChanged,
                    "Timeful poll returned no parseable candidate dates or times.");
            }

            var latestEnd = candidates.Max(c => c.EvaluationSlot.End);
            var now = clock.GetCurrentInstant();
            if (latestEnd <= now)
            {
                return PollSyncResult.Archived(
                    eventData.Name,
                    latestEnd,
                    "All candidate dates in this Timeful poll are in the past.");
            }

            var window = new Interval(
                candidates.Min(c => c.EvaluationSlot.Start) - Duration.FromHours(1),
                latestEnd + Duration.FromHours(1));
            var busyIntervals = await context.FetchBusyIntervalsAsync(window, ct);

            var evaluations = availabilityEngine.EvaluateCandidateSlots(
                candidates.Select(c => c.EvaluationSlot).ToList(),
                busyIntervals,
                context.Settings,
                context.Poll.RespectWorkingHours);

            var availableTimestamps = new List<Instant>();
            var ifNeededTimestamps = new List<Instant>();

            for (var i = 0; i < evaluations.Count; i++)
            {
                switch (evaluations[i].Status)
                {
                    case SlotEvaluationStatus.Available:
                        availableTimestamps.Add(candidates[i].SubmitTimestamp);
                        break;

                    case SlotEvaluationStatus.BufferConflict when context.Poll.MarkBufferOverlapAsMaybe:
                        ifNeededTimestamps.Add(candidates[i].SubmitTimestamp);
                        break;
                }
            }

            var targetEventId = !string.IsNullOrWhiteSpace(eventData.Id)
                ? eventData.Id
                : context.Poll.ExternalPollId;

            if (!isSessionMode &&
                TryExtractPreviousGuestName(context.Poll.ExternalResponseId, out var previousGuestName) &&
                !string.Equals(previousGuestName, context.Poll.ParticipantName, StringComparison.Ordinal))
            {
                await RenameGuestAsync(targetEventId, previousGuestName, context.Poll.ParticipantName, ct);
            }

            await SubmitResponseAsync(
                targetEventId,
                isSessionMode,
                context.Poll.ParticipantName,
                context.Poll.ParticipantEmail,
                availableTimestamps,
                ifNeededTimestamps,
                sessionCookie,
                ct);

            var responseId = isSessionMode
                ? SessionResponseId
                : $"{GuestResponseIdPrefix}{context.Poll.ParticipantName}";

            return PollSyncResult.Success(
                evaluated: evaluations.Count,
                available: availableTimestamps.Count,
                maybe: ifNeededTimestamps.Count,
                title: eventData.Name,
                responseId: responseId,
                latestEnd: latestEnd);
        }
        catch (TimefulApiException ex)
        {
            logger.LogWarning(ex, "Timeful sync error ({Code}) for poll {PollId}", ex.ErrorCode, context.Poll.Id);
            return ex.RequiresAction
                ? PollSyncResult.ActionRequired(ex.ErrorCode, ex.Message)
                : PollSyncResult.Failure(ex.ErrorCode, ex.Message, ex.IsTransient);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Network error syncing Timeful poll {PollId}", context.Poll.Id);
            return PollSyncResult.Failure(
                PollSyncErrorCode.NetworkError,
                $"Network error communicating with Timeful: {ex.Message}",
                transient: true);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Timeout syncing Timeful poll {PollId}", context.Poll.Id);
            return PollSyncResult.Failure(
                PollSyncErrorCode.NetworkError,
                "Request to Timeful timed out.",
                transient: true);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Failed to deserialize Timeful response payload for poll {PollId}", context.Poll.Id);
            return PollSyncResult.Failure(
                PollSyncErrorCode.SchemaChanged,
                $"Unexpected Timeful response format: {ex.Message}",
                transient: false);
        }
    }

    internal static IReadOnlyList<TimefulCandidate> BuildCandidates(
        TimefulEvent ev,
        UserSettings settings,
        bool respectWorkingHours)
    {
        var incrementMinutes = ev.TimeIncrement is > 0 and <= 240 ? ev.TimeIncrement.Value : 15;
        var slotDuration = Duration.FromMinutes(incrementMinutes);

        var candidatesBySubmitTimestamp = new Dictionary<Instant, TimefulCandidate>();

        if (ev.DaysOnly == true)
        {
            if (ev.Dates is null || ev.Dates.Count == 0)
            {
                return [];
            }

            var hostZone = DateTimeZoneProviders.Tzdb.GetZoneOrNull(settings.TimeZoneId) ?? DateTimeZone.Utc;
            var windowsByDay = BuildWindowLookup(settings.WeeklyWindows);

            foreach (var rawDate in ev.Dates)
            {
                if (!TryParseInstant(rawDate, out var submitInstant))
                {
                    continue;
                }

                // Timeful stores daysOnly dates as UTC midnight (YYYY-MM-DDT00:00:00Z).
                var localDate = submitInstant.InUtc().Date;
                var (startTime, endTime) = respectWorkingHours && windowsByDay.TryGetValue(localDate.DayOfWeek, out var window)
                    ? window
                    : (new LocalTime(9, 0), new LocalTime(17, 0));

                var evalStart = hostZone.AtLeniently(localDate + startTime).ToInstant();
                var evalEnd = hostZone.AtLeniently(localDate + endTime).ToInstant();
                if (evalEnd <= evalStart)
                {
                    continue;
                }

                candidatesBySubmitTimestamp.TryAdd(
                    submitInstant,
                    new TimefulCandidate(new Interval(evalStart, evalEnd), submitInstant));
            }
        }
        else if (ev.HasSpecificTimes == true && ev.Times is { Count: > 0 })
        {
            foreach (var rawTime in ev.Times)
            {
                if (!TryParseInstant(rawTime, out var startInstant))
                {
                    continue;
                }

                candidatesBySubmitTimestamp.TryAdd(
                    startInstant,
                    new TimefulCandidate(new Interval(startInstant, startInstant + slotDuration), startInstant));
            }
        }
        else
        {
            if (ev.Dates is null || ev.Dates.Count == 0 || ev.Duration is null or <= 0)
            {
                return [];
            }

            var totalMinutes = (long)Math.Round(ev.Duration.Value * 60d);
            if (totalMinutes <= 0)
            {
                return [];
            }

            var windowDuration = Duration.FromMinutes(totalMinutes);

            foreach (var rawDate in ev.Dates)
            {
                if (!TryParseInstant(rawDate, out var dayStart))
                {
                    continue;
                }

                var dayEnd = dayStart + windowDuration;
                var cursor = dayStart;
                while (cursor + slotDuration <= dayEnd)
                {
                    candidatesBySubmitTimestamp.TryAdd(
                        cursor,
                        new TimefulCandidate(new Interval(cursor, cursor + slotDuration), cursor));
                    cursor += slotDuration;
                }
            }
        }

        return candidatesBySubmitTimestamp.Values
            .OrderBy(c => c.EvaluationSlot.Start)
            .ThenBy(c => c.SubmitTimestamp)
            .ToList();
    }

    private async Task<TimefulEvent?> FetchEventAsync(string pollId, string? sessionCookie, CancellationToken ct)
    {
        var url = $"{ApiBaseUrl}/events/{Uri.EscapeDataString(pollId)}";
        using var request = CreateRequest(HttpMethod.Get, url, sessionCookie);
        using var response = await httpClient.SendAsync(request, ct);

        var body = await response.Content.ReadAsStringAsync(ct);
        EnsureSuccessOrThrow(response, body, isRenameRequest: false);

        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        if (LooksLikeHtml(response, body))
        {
            if (LooksLikeAntiBotChallenge(body))
            {
                throw new TimefulApiException(
                    PollSyncErrorCode.AntiBotChallenge,
                    "Timeful presented a Cloudflare or anti-bot verification challenge. Please update this poll manually or retry later.",
                    isTransient: false,
                    requiresAction: true);
            }

            throw new TimefulApiException(
                PollSyncErrorCode.SchemaChanged,
                "Timeful returned HTML instead of JSON event data.",
                isTransient: false,
                requiresAction: false);
        }

        return JsonSerializer.Deserialize<TimefulEvent>(body, JsonOptions);
    }

    private async Task RenameGuestAsync(
        string eventId,
        string oldName,
        string newName,
        CancellationToken ct)
    {
        var url = $"{ApiBaseUrl}/events/{Uri.EscapeDataString(eventId)}/rename-user";
        using var request = CreateRequest(HttpMethod.Post, url, sessionCookie: null);
        request.Content = JsonContent.Create(new
        {
            oldName,
            newName
        });

        using var response = await httpClient.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        EnsureSuccessOrThrow(response, body, isRenameRequest: true);
    }

    private async Task SubmitResponseAsync(
        string eventId,
        bool isSessionMode,
        string participantName,
        string? participantEmail,
        IReadOnlyList<Instant> availableTimestamps,
        IReadOnlyList<Instant> ifNeededTimestamps,
        string? sessionCookie,
        CancellationToken ct)
    {
        var url = $"{ApiBaseUrl}/events/{Uri.EscapeDataString(eventId)}/response";
        using var request = CreateRequest(HttpMethod.Post, url, sessionCookie);

        var formattedAvailable = availableTimestamps.Select(InstantPattern.General.Format).ToList();
        var formattedIfNeeded = ifNeededTimestamps.Select(InstantPattern.General.Format).ToList();

        object payload = isSessionMode
            ? new
            {
                guest = false,
                availability = formattedAvailable,
                ifNeeded = formattedIfNeeded
            }
            : new
            {
                guest = true,
                name = participantName,
                email = participantEmail ?? string.Empty,
                availability = formattedAvailable,
                ifNeeded = formattedIfNeeded
            };

        request.Content = JsonContent.Create(payload);

        using var response = await httpClient.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        EnsureSuccessOrThrow(response, body, isRenameRequest: false);
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, string? sessionCookie)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("Origin", "https://timeful.app");
        request.Headers.TryAddWithoutValidation("Referer", "https://timeful.app/");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");

        if (!string.IsNullOrWhiteSpace(sessionCookie))
        {
            request.Headers.TryAddWithoutValidation("Cookie", sessionCookie);
        }

        return request;
    }

    private static void EnsureSuccessOrThrow(HttpResponseMessage response, string body, bool isRenameRequest)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        if (LooksLikeAntiBotChallenge(body))
        {
            throw new TimefulApiException(
                PollSyncErrorCode.AntiBotChallenge,
                "Timeful presented a Cloudflare or anti-bot verification challenge. Please update this poll manually or retry later.",
                isTransient: false,
                requiresAction: true);
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new TimefulApiException(
                PollSyncErrorCode.PollNotFound,
                "Timeful poll was not found (HTTP 404).",
                isTransient: false,
                requiresAction: false);
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new TimefulApiException(
                PollSyncErrorCode.RateLimited,
                "Timeful rate-limited the sync request (HTTP 429).",
                isTransient: true,
                requiresAction: false);
        }

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            var errMsg = TryReadApiError(body);
            throw new TimefulApiException(
                PollSyncErrorCode.AuthRequired,
                $"Timeful rejected the request ({(int)response.StatusCode}{(errMsg is not null ? $": {errMsg}" : "")}). Refresh or clear your Timeful session cookie for this poll.",
                isTransient: false,
                requiresAction: true);
        }

        if (isRenameRequest && response.StatusCode == HttpStatusCode.BadRequest)
        {
            var errMsg = TryReadApiError(body) ?? Truncate(body, 250);
            throw new TimefulApiException(
                PollSyncErrorCode.UnexpectedError,
                $"Could not rename Timeful guest response: {errMsg}. Choose a distinct participant name to avoid overwriting another guest.",
                isTransient: false,
                requiresAction: true);
        }

        var apiError = TryReadApiError(body);
        var detail = apiError ?? Truncate(body, 250);
        throw new TimefulApiException(
            PollSyncErrorCode.NetworkError,
            $"Timeful returned HTTP {(int)response.StatusCode}{(string.IsNullOrWhiteSpace(detail) ? "" : $": {detail}")}",
            isTransient: (int)response.StatusCode >= 500,
            requiresAction: false);
    }

    private static string? NormalizeSessionCookie(string? rawToken)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return null;
        }

        var trimmed = rawToken.Trim();
        return trimmed.Contains('=', StringComparison.Ordinal)
            ? trimmed
            : $"session={trimmed}";
    }

    private static bool TryExtractPreviousGuestName(string? externalResponseId, out string previousName)
    {
        previousName = string.Empty;
        if (string.IsNullOrWhiteSpace(externalResponseId) ||
            !externalResponseId.StartsWith(GuestResponseIdPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var candidate = externalResponseId[GuestResponseIdPrefix.Length..];
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        previousName = candidate;
        return true;
    }

    private static Dictionary<IsoDayOfWeek, (LocalTime Start, LocalTime End)> BuildWindowLookup(
        IEnumerable<DailyWorkingWindow> windows)
    {
        var lookup = new Dictionary<IsoDayOfWeek, (LocalTime, LocalTime)>();
        foreach (var w in windows)
        {
            if (!w.Enabled)
            {
                continue;
            }

            var start = WorkingTimePattern.Parse(w.StartTime);
            var end = WorkingTimePattern.Parse(w.EndTime);
            if (start.Success && end.Success && end.Value > start.Value)
            {
                lookup[w.DayOfWeek] = (start.Value, end.Value);
            }
        }

        return lookup;
    }

    private static bool TryParseInstant(string? value, out Instant instant)
    {
        instant = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        var extended = InstantPattern.ExtendedIso.Parse(trimmed);
        if (extended.Success)
        {
            instant = extended.Value;
            return true;
        }

        var general = InstantPattern.General.Parse(trimmed);
        if (general.Success)
        {
            instant = general.Value;
            return true;
        }

        if (DateTimeOffset.TryParse(trimmed, out var dto))
        {
            instant = Instant.FromDateTimeOffset(dto);
            return true;
        }

        return false;
    }

    private static bool LooksLikeHtml(HttpResponseMessage response, string body)
    {
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType is not null && mediaType.Contains("html", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var trimmed = body.TrimStart();
        return trimmed.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("<html", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeAntiBotChallenge(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        return body.Contains("cf-browser-verification", StringComparison.OrdinalIgnoreCase) ||
               body.Contains("challenges.cloudflare.com", StringComparison.OrdinalIgnoreCase) ||
               body.Contains("Just a moment...", StringComparison.OrdinalIgnoreCase) ||
               body.Contains("cf-turnstile", StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryReadApiError(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("error", out var errEl) &&
                errEl.ValueKind == JsonValueKind.String)
            {
                return errEl.GetString();
            }
        }
        catch (JsonException)
        {
            // Non-JSON error body
        }

        return null;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";

    internal readonly record struct TimefulCandidate(Interval EvaluationSlot, Instant SubmitTimestamp);

    internal sealed class TimefulEvent
    {
        [JsonPropertyName("_id")]
        public string? Id { get; set; }

        [JsonPropertyName("shortId")]
        public string? ShortId { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("type")]
        public string? Type { get; set; }

        [JsonPropertyName("duration")]
        public float? Duration { get; set; }

        [JsonPropertyName("dates")]
        public List<string>? Dates { get; set; }

        [JsonPropertyName("hasSpecificTimes")]
        public bool? HasSpecificTimes { get; set; }

        [JsonPropertyName("times")]
        public List<string>? Times { get; set; }

        [JsonPropertyName("timeIncrement")]
        public int? TimeIncrement { get; set; }

        [JsonPropertyName("daysOnly")]
        public bool? DaysOnly { get; set; }

        [JsonPropertyName("isSignUpForm")]
        public bool? IsSignUpForm { get; set; }

        [JsonPropertyName("isArchived")]
        public bool? IsArchived { get; set; }

        [JsonPropertyName("isDeleted")]
        public bool? IsDeleted { get; set; }

        [JsonPropertyName("scheduledEvent")]
        public JsonElement? ScheduledEvent { get; set; }

        [JsonPropertyName("collectEmails")]
        public bool? CollectEmails { get; set; }

        [JsonPropertyName("blindAvailabilityEnabled")]
        public bool? BlindAvailabilityEnabled { get; set; }
    }

    private sealed class TimefulApiException(
        PollSyncErrorCode errorCode,
        string message,
        bool isTransient,
        bool requiresAction) : Exception(message)
    {
        public PollSyncErrorCode ErrorCode { get; } = errorCode;
        public bool IsTransient { get; } = isTransient;
        public bool RequiresAction { get; } = requiresAction;
    }
}
