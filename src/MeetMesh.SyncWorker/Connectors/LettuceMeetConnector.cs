using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeetMesh.Core.Availability;
using MeetMesh.Core.Entities;
using Microsoft.Extensions.Logging;
using NodaTime;
using NodaTime.Text;

namespace MeetMesh.SyncWorker.Connectors;

public sealed class LettuceMeetConnector(
    HttpClient httpClient,
    IAvailabilityEngine availabilityEngine,
    IClock clock,
    ILogger<LettuceMeetConnector> logger) : IPollConnector
{
    public const string GraphQlEndpoint = "https://api.lettucemeet.com/graphql";

    private const string EventQuery = """
        query EventQuery($id: ID!) {
          event(id: $id) {
            id
            title
            type
            pollStartTime
            pollEndTime
            timeZone
            pollDates
            isScheduled
            pollResponses {
              id
              user {
                __typename
                ... on AnonymousUser {
                  name
                  email
                }
                ... on User {
                  name
                  email
                }
              }
            }
          }
        }
        """;

    private const string CreateResponseMutation = """
        mutation CreatePollResponse($input: CreatePollResponseInput!) {
          createPollResponse(input: $input) {
            pollResponse {
              id
            }
          }
        }
        """;

    private const string UpdateResponseMutation = """
        mutation UpdatePollResponse($input: UpdatePollResponseInput!) {
          updatePollResponse(input: $input) {
            pollResponse {
              id
            }
          }
        }
        """;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly LocalDatePattern IsoDatePattern = LocalDatePattern.Iso;
    private static readonly LocalTimePattern TimePattern = LocalTimePattern.ExtendedIso;

    public PollProvider Provider => PollProvider.LettuceMeet;

    public async Task<PollSyncResult> SyncAsync(PollSyncContext context, CancellationToken ct = default)
    {
        try
        {
            var eventData = await FetchEventAsync(context.Poll.ExternalPollId, context.DecryptedProviderToken, ct);
            if (eventData is null)
            {
                return PollSyncResult.Failure(
                    PollSyncErrorCode.PollNotFound,
                    $"LettuceMeet poll '{context.Poll.ExternalPollId}' was not found or returned empty data.");
            }

            if (eventData.IsScheduled == true)
            {
                return PollSyncResult.Archived(
                    eventData.Title,
                    reason: "LettuceMeet poll has already been scheduled/closed.");
            }

            var candidates = BuildCandidateSlots(eventData);
            if (candidates.Count == 0)
            {
                return PollSyncResult.Failure(
                    PollSyncErrorCode.SchemaChanged,
                    "LettuceMeet poll returned no parseable candidate dates or times.");
            }

            var latestEnd = candidates.Max(c => c.End);
            var now = clock.GetCurrentInstant();
            if (latestEnd <= now)
            {
                return PollSyncResult.Archived(
                    eventData.Title,
                    latestEnd,
                    "All candidate dates in this LettuceMeet poll are in the past.");
            }

            var window = new Interval(candidates.Min(c => c.Start) - Duration.FromHours(1), latestEnd + Duration.FromHours(1));
            var busyIntervals = await context.FetchBusyIntervalsAsync(window, ct);

            var evaluations = availabilityEngine.EvaluateCandidateSlots(
                candidates,
                busyIntervals,
                context.Settings,
                context.Poll.RespectWorkingHours);

            var availableSlots = evaluations
                .Where(e => e.Status == SlotEvaluationStatus.Available)
                .Select(e => e.Slot)
                .ToList();

            var mergedAvailableBlocks = availabilityEngine.MergeIntervals(availableSlots);

            var existingResponseId = context.Poll.ExternalResponseId
                ?? FindMatchingResponseId(eventData, context.Poll.ParticipantName, context.Poll.ParticipantEmail);

            var responseId = await SubmitAvailabilityAsync(
                context.Poll.ExternalPollId,
                existingResponseId,
                context.Poll.ParticipantName,
                context.Poll.ParticipantEmail,
                mergedAvailableBlocks,
                context.DecryptedProviderToken,
                ct);

            return PollSyncResult.Success(
                evaluated: evaluations.Count,
                available: availableSlots.Count,
                maybe: 0,
                title: eventData.Title,
                responseId: responseId ?? existingResponseId,
                latestEnd: latestEnd);
        }
        catch (LettuceMeetApiException ex)
        {
            logger.LogWarning(ex, "LettuceMeet sync error ({Code}) for poll {PollId}", ex.ErrorCode, context.Poll.Id);
            return ex.ErrorCode == PollSyncErrorCode.AuthRequired
                ? PollSyncResult.ActionRequired(ex.ErrorCode, ex.Message)
                : PollSyncResult.Failure(ex.ErrorCode, ex.Message, ex.IsTransient);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Network error syncing LettuceMeet poll {PollId}", context.Poll.Id);
            return PollSyncResult.Failure(
                PollSyncErrorCode.NetworkError,
                $"Network error communicating with LettuceMeet: {ex.Message}",
                transient: true);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Timeout syncing LettuceMeet poll {PollId}", context.Poll.Id);
            return PollSyncResult.Failure(
                PollSyncErrorCode.NetworkError,
                "Request to LettuceMeet timed out.",
                transient: true);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Failed to deserialize LettuceMeet GraphQL payload for poll {PollId}", context.Poll.Id);
            return PollSyncResult.Failure(
                PollSyncErrorCode.SchemaChanged,
                $"Unexpected LettuceMeet response format: {ex.Message}",
                transient: false);
        }
    }

    internal static IReadOnlyList<Interval> BuildCandidateSlots(LettuceMeetEvent ev)
    {
        if (ev.PollDates is null || ev.PollDates.Count == 0)
        {
            return [];
        }

        var zone = DateTimeZoneProviders.Tzdb.GetZoneOrNull(ev.TimeZone ?? "UTC") ?? DateTimeZone.Utc;
        var startTime = ParsePollTime(ev.PollStartTime, new LocalTime(9, 0));
        var endTime = ParsePollTime(ev.PollEndTime, new LocalTime(17, 0));
        if (endTime <= startTime)
        {
            endTime = new LocalTime(23, 30);
        }

        var slotDuration = Duration.FromMinutes(30);
        var slots = new List<Interval>();

        foreach (var rawDate in ev.PollDates)
        {
            if (string.IsNullOrWhiteSpace(rawDate))
            {
                continue;
            }

            var datePart = rawDate.Length >= 10 ? rawDate[..10] : rawDate;
            var parsedDate = IsoDatePattern.Parse(datePart);
            if (!parsedDate.Success)
            {
                continue;
            }

            var dayStart = zone.AtLeniently(parsedDate.Value + startTime).ToInstant();
            var dayEnd = zone.AtLeniently(parsedDate.Value + endTime).ToInstant();

            var cursor = dayStart;
            while (cursor + slotDuration <= dayEnd)
            {
                slots.Add(new Interval(cursor, cursor + slotDuration));
                cursor += slotDuration;
            }
        }

        return slots;
    }

    private static LocalTime ParsePollTime(string? value, LocalTime fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        // Handles "1970-01-01T09:00:00.000Z", "09:00:00.000Z", "09:00:00", or "09:00"
        var trimmed = value.Trim();
        var tIndex = trimmed.IndexOf('T');
        if (tIndex >= 0 && tIndex + 1 < trimmed.Length)
        {
            trimmed = trimmed[(tIndex + 1)..];
        }

        var clean = trimmed.Split('.', 'Z', '+', '-')[0];
        var parsed = TimePattern.Parse(clean);
        if (parsed.Success)
        {
            return parsed.Value;
        }

        var shortPattern = LocalTimePattern.CreateWithInvariantCulture("HH:mm");
        var shortParsed = shortPattern.Parse(clean);
        return shortParsed.Success ? shortParsed.Value : fallback;
    }

    private static string? FindMatchingResponseId(LettuceMeetEvent ev, string participantName, string? participantEmail)
    {
        if (ev.PollResponses is null)
        {
            return null;
        }

        foreach (var resp in ev.PollResponses)
        {
            if (resp.User is null) continue;
            if (!string.IsNullOrWhiteSpace(participantEmail) &&
                string.Equals(resp.User.Email, participantEmail, StringComparison.OrdinalIgnoreCase))
            {
                return resp.Id;
            }

            if (string.Equals(resp.User.Name, participantName, StringComparison.OrdinalIgnoreCase))
            {
                return resp.Id;
            }
        }

        return null;
    }

    private async Task<LettuceMeetEvent?> FetchEventAsync(string pollId, string? bearerToken, CancellationToken ct)
    {
        var payload = new
        {
            operationName = "EventQuery",
            query = EventQuery,
            variables = new { id = pollId }
        };

        using var doc = await SendGraphQlAsync(payload, bearerToken, ct);
        if (!doc.RootElement.TryGetProperty("data", out var data) ||
            !data.TryGetProperty("event", out var eventEl) ||
            eventEl.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return eventEl.Deserialize<LettuceMeetEvent>(JsonOptions);
    }

    private async Task<string?> SubmitAvailabilityAsync(
        string eventId,
        string? existingResponseId,
        string participantName,
        string? participantEmail,
        IReadOnlyList<Interval> availabilities,
        string? bearerToken,
        CancellationToken ct)
    {
        var formattedBlocks = availabilities.Select(a => new
        {
            start = InstantPattern.ExtendedIso.Format(a.Start),
            end = InstantPattern.ExtendedIso.Format(a.End)
        }).ToList();

        object payload = !string.IsNullOrWhiteSpace(existingResponseId)
            ? new
            {
                operationName = "UpdatePollResponse",
                query = UpdateResponseMutation,
                variables = new
                {
                    input = new
                    {
                        id = existingResponseId,
                        availabilities = formattedBlocks
                    }
                }
            }
            : new
            {
                operationName = "CreatePollResponse",
                query = CreateResponseMutation,
                variables = new
                {
                    input = new
                    {
                        eventId,
                        name = participantName,
                        email = participantEmail,
                        availabilities = formattedBlocks
                    }
                }
            };

        using var doc = await SendGraphQlAsync(payload, bearerToken, ct);
        if (doc.RootElement.TryGetProperty("data", out var data))
        {
            if (TryReadPollResponseId(data, "createPollResponse", out var createdId))
            {
                return createdId;
            }

            if (TryReadPollResponseId(data, "updatePollResponse", out var updatedId))
            {
                return updatedId;
            }
        }

        return existingResponseId;
    }

    private static bool TryReadPollResponseId(JsonElement data, string mutationField, out string? responseId)
    {
        responseId = null;
        if (!data.TryGetProperty(mutationField, out var payload) || payload.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (payload.TryGetProperty("pollResponse", out var pollResponse) &&
            pollResponse.ValueKind == JsonValueKind.Object &&
            pollResponse.TryGetProperty("id", out var nestedId))
        {
            responseId = ReadScalarAsString(nestedId);
            return !string.IsNullOrWhiteSpace(responseId);
        }

        if (payload.TryGetProperty("id", out var directId))
        {
            responseId = ReadScalarAsString(directId);
            return !string.IsNullOrWhiteSpace(responseId);
        }

        return false;
    }

    private async Task<JsonDocument> SendGraphQlAsync(object payload, string? bearerToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, GraphQlEndpoint)
        {
            Content = JsonContent.Create(payload)
        };
        request.Headers.TryAddWithoutValidation("Origin", "https://lettucemeet.com");
        request.Headers.TryAddWithoutValidation("Referer", "https://lettucemeet.com/");

        if (!string.IsNullOrWhiteSpace(bearerToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        using var response = await httpClient.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new LettuceMeetApiException(
                PollSyncErrorCode.RateLimited,
                "LettuceMeet rate-limited the sync request (HTTP 429).",
                isTransient: true);
        }

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new LettuceMeetApiException(
                PollSyncErrorCode.AuthRequired,
                "LettuceMeet rejected the request (401/403). Provide or refresh your LettuceMeet session token for this poll.",
                isTransient: false);
        }

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            if (response.StatusCode == HttpStatusCode.BadRequest)
            {
                TryThrowGraphQlErrorFromBody(body);
            }

            throw new LettuceMeetApiException(
                PollSyncErrorCode.NetworkError,
                $"LettuceMeet returned HTTP {(int)response.StatusCode}: {Truncate(body, 250)}",
                isTransient: (int)response.StatusCode >= 500);
        }

        var stream = await response.Content.ReadAsStreamAsync(ct);
        var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

        if (doc.RootElement.TryGetProperty("errors", out var errors) &&
            errors.ValueKind == JsonValueKind.Array &&
            errors.GetArrayLength() > 0)
        {
            var ex = BuildGraphQlException(errors);
            doc.Dispose();
            throw ex;
        }

        return doc;
    }

    private static void TryThrowGraphQlErrorFromBody(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return;
        }

        try
        {
            using var errorDoc = JsonDocument.Parse(body);
            if (errorDoc.RootElement.TryGetProperty("errors", out var errors) &&
                errors.ValueKind == JsonValueKind.Array &&
                errors.GetArrayLength() > 0)
            {
                throw BuildGraphQlException(errors);
            }
        }
        catch (JsonException)
        {
            // Fall through to generic HTTP error handling.
        }
    }

    private static LettuceMeetApiException BuildGraphQlException(JsonElement errors)
    {
        var firstMsg = errors[0].TryGetProperty("message", out var msgEl)
            ? msgEl.GetString() ?? "Unknown GraphQL error"
            : "Unknown GraphQL error";

        var code = firstMsg.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase) ||
                   firstMsg.Contains("Forbidden", StringComparison.OrdinalIgnoreCase) ||
                   firstMsg.Contains("authenticated", StringComparison.OrdinalIgnoreCase)
            ? PollSyncErrorCode.AuthRequired
            : firstMsg.Contains("Cannot query field", StringComparison.OrdinalIgnoreCase) ||
              firstMsg.Contains("Unknown argument", StringComparison.OrdinalIgnoreCase) ||
              firstMsg.Contains("Unknown type", StringComparison.OrdinalIgnoreCase) ||
              firstMsg.Contains("is not defined by type", StringComparison.OrdinalIgnoreCase)
                ? PollSyncErrorCode.SchemaChanged
                : PollSyncErrorCode.UnexpectedError;

        return new LettuceMeetApiException(code, $"LettuceMeet GraphQL error: {firstMsg}", isTransient: false);
    }

    private static string? ReadScalarAsString(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";

    internal sealed class LettuceMeetEvent
    {
        [JsonPropertyName("id")]
        [JsonConverter(typeof(FlexibleStringJsonConverter))]
        public string? Id { get; set; }

        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("type")]
        [JsonConverter(typeof(FlexibleStringJsonConverter))]
        public string? Type { get; set; }

        [JsonPropertyName("pollStartTime")]
        [JsonConverter(typeof(FlexibleStringJsonConverter))]
        public string? PollStartTime { get; set; }

        [JsonPropertyName("pollEndTime")]
        [JsonConverter(typeof(FlexibleStringJsonConverter))]
        public string? PollEndTime { get; set; }

        [JsonPropertyName("timeZone")]
        public string? TimeZone { get; set; }

        [JsonPropertyName("pollDates")]
        [JsonConverter(typeof(FlexibleStringListJsonConverter))]
        public List<string>? PollDates { get; set; }

        [JsonPropertyName("isScheduled")]
        public bool? IsScheduled { get; set; }

        [JsonPropertyName("pollResponses")]
        public List<LettuceMeetResponse>? PollResponses { get; set; }
    }

    internal sealed class LettuceMeetResponse
    {
        [JsonPropertyName("id")]
        [JsonConverter(typeof(FlexibleStringJsonConverter))]
        public string? Id { get; set; }

        [JsonPropertyName("user")]
        public LettuceMeetUser? User { get; set; }
    }

    internal sealed class LettuceMeetUser
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("email")] public string? Email { get; set; }
    }

    internal sealed class FlexibleStringJsonConverter : JsonConverter<string?>
    {
        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            return reader.TokenType switch
            {
                JsonTokenType.Null => null,
                JsonTokenType.String => reader.GetString(),
                JsonTokenType.Number => ReadNumberAsString(ref reader),
                JsonTokenType.True => "true",
                JsonTokenType.False => "false",
                _ => throw new JsonException($"Unexpected token {reader.TokenType} when parsing string value.")
            };
        }

        private static string ReadNumberAsString(ref Utf8JsonReader reader)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            return doc.RootElement.GetRawText();
        }

        public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
        {
            if (value is null)
            {
                writer.WriteNullValue();
            }
            else
            {
                writer.WriteStringValue(value);
            }
        }
    }

    internal sealed class FlexibleStringListJsonConverter : JsonConverter<List<string>?>
    {
        public override List<string>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null)
            {
                return null;
            }

            if (reader.TokenType != JsonTokenType.StartArray)
            {
                throw new JsonException($"Expected array when parsing string list, got {reader.TokenType}.");
            }

            var list = new List<string>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType == JsonTokenType.Null)
                {
                    continue;
                }

                if (reader.TokenType == JsonTokenType.String)
                {
                    var s = reader.GetString();
                    if (s is not null)
                    {
                        list.Add(s);
                    }
                }
                else if (reader.TokenType == JsonTokenType.Number)
                {
                    using var doc = JsonDocument.ParseValue(ref reader);
                    list.Add(doc.RootElement.GetRawText());
                }
                else
                {
                    using var _ = JsonDocument.ParseValue(ref reader);
                }
            }

            return list;
        }

        public override void Write(Utf8JsonWriter writer, List<string>? value, JsonSerializerOptions options)
        {
            if (value is null)
            {
                writer.WriteNullValue();
                return;
            }

            writer.WriteStartArray();
            foreach (var item in value)
            {
                writer.WriteStringValue(item);
            }
            writer.WriteEndArray();
        }
    }

    private sealed class LettuceMeetApiException(PollSyncErrorCode errorCode, string message, bool isTransient)
        : Exception(message)
    {
        public PollSyncErrorCode ErrorCode { get; } = errorCode;
        public bool IsTransient { get; } = isTransient;
    }
}
