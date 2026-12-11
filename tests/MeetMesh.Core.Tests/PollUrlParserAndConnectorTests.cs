using System.Net;
using System.Text;
using MeetMesh.Core.Availability;
using MeetMesh.Core.Entities;
using MeetMesh.Core.Polls;
using MeetMesh.SyncWorker.Connectors;
using MeetMesh.SyncWorker.Notifications;
using Microsoft.Extensions.Logging.Abstractions;
using NodaTime;
using Xunit;

namespace MeetMesh.Core.Tests;

public sealed class PollUrlParserAndConnectorTests
{
    [Theory]
    [InlineData("https://lettucemeet.com/l/AbC123", PollProvider.LettuceMeet, "AbC123")]
    [InlineData("https://www.lettucemeet.com/event/my-poll_99/", PollProvider.LettuceMeet, "my-poll_99")]
    [InlineData("https://datumprikker.nl/p/xyz789", PollProvider.Datumprikker, "xyz789")]
    [InlineData("https://www.datumprikker.com/afspraak/dinner-2026", PollProvider.Datumprikker, "dinner-2026")]
    [InlineData("https://timeful.app/e/AbC123", PollProvider.Timeful, "AbC123")]
    [InlineData("https://www.timeful.app/e/65f1a2b3c4d5e6f7a8b9c0d1/", PollProvider.Timeful, "65f1a2b3c4d5e6f7a8b9c0d1")]
    [InlineData("https://schej.it/e/legacy_42/responded", PollProvider.Timeful, "legacy_42")]
    public void TryParse_ValidUrls_ExtractsProviderAndPollId(string url, PollProvider expectedProvider, string expectedId)
    {
        var ok = PollUrlParser.TryParse(url, out var parsed, out var error);

        Assert.True(ok, error);
        Assert.NotNull(parsed);
        Assert.Equal(expectedProvider, parsed!.Provider);
        Assert.Equal(expectedId, parsed.ExternalPollId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-url")]
    [InlineData("https://example.com/poll/123")]
    [InlineData("https://lettucemeet.com/")]
    [InlineData("https://timeful.app/")]
    [InlineData("https://timeful.app/g/team-group")]
    [InlineData("https://timeful.app/s/signup-form")]
    public void TryParse_InvalidOrUnsupportedUrls_ReturnsFalse(string url)
    {
        var ok = PollUrlParser.TryParse(url, out var parsed, out var error);
        Assert.False(ok);
        Assert.Null(parsed);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.0.0.5", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("192.168.1.10", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("::1", true)]
    [InlineData("fc00::1", true)]
    [InlineData("93.184.216.34", false)]
    [InlineData("1.1.1.1", false)]
    public void FailureWebhookNotifier_BlocksPrivateAndLoopbackIps(string ip, bool expectedRestricted)
    {
        var addr = IPAddress.Parse(ip);
        Assert.Equal(expectedRestricted, FailureWebhookNotifier.IsRestrictedAddress(addr));
    }

    [Fact]
    public async Task LettuceMeetConnector_QueriesGraphQlEvaluatesBusyAndSubmitsAvailability()
    {
        var fixedClock = new FakeClock(Instant.FromUtc(2026, 12, 10, 8, 0));
        var calls = new List<string>();

        var handler = new StubHttpMessageHandler(async req =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            calls.Add(body);

            if (body.Contains("EventQuery"))
            {
                return JsonResponse(
                    """
                    {
                      "data": {
                        "event": {
                          "id": "lm-123",
                          "title": "Architecture Review",
                          "type": "SPECIFIC_DATES",
                          "pollStartTime": "09:00:00",
                          "pollEndTime": "11:00:00",
                          "timeZone": "UTC",
                          "pollDates": ["2026-12-14"],
                          "isScheduled": false,
                          "pollResponses": []
                        }
                      }
                    }
                    """);
            }

            return JsonResponse("""{ "data": { "createPollResponse": { "pollResponse": { "id": "resp-999" } } } }""");
        });

        using var http = new HttpClient(handler);
        var connector = new LettuceMeetConnector(
            http,
            new AvailabilityEngine(),
            fixedClock,
            NullLogger<LettuceMeetConnector>.Instance);

        var poll = new SyncedPoll
        {
            UserId = Guid.NewGuid(),
            Provider = PollProvider.LettuceMeet,
            PollUrl = "https://lettucemeet.com/l/lm-123",
            ExternalPollId = "lm-123",
            ParticipantName = "Alice",
            ParticipantEmail = "alice@meetmesh.local",
            RespectWorkingHours = true
        };

        var settings = new UserSettings
        {
            UserId = poll.UserId,
            TimeZoneId = "UTC",
            BufferBeforeMinutes = 0,
            BufferAfterMinutes = 0,
            WeeklyWindows = UserSettings.CreateDefaultWindows()
        };

        // Busy 09:30–10:00 UTC -> out of 4 x 30m slots (09:00, 09:30, 10:00, 10:30), 3 should be available
        var busy = new[]
        {
            new Interval(Instant.FromUtc(2026, 12, 14, 9, 30), Instant.FromUtc(2026, 12, 14, 10, 0))
        };

        var result = await connector.SyncAsync(new PollSyncContext(
            poll,
            settings,
            null,
            (_, _) => Task.FromResult<IReadOnlyList<Interval>>(busy)));

        Assert.Equal(PollSyncStatus.Synced, result.Status);
        Assert.Equal("Architecture Review", result.PollTitle);
        Assert.Equal("resp-999", result.ExternalResponseId);
        Assert.Equal(4, result.SlotsEvaluated);
        Assert.Equal(3, result.SlotsMarkedAvailable);
        Assert.Equal(2, calls.Count);
        Assert.Contains("CreatePollResponse", calls[1]);
    }

    [Fact]
    public async Task LettuceMeetConnector_ScheduledEvent_ReturnsArchived()
    {
        var fixedClock = new FakeClock(Instant.FromUtc(2026, 12, 10, 8, 0));
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(JsonResponse(
            """
            {
              "data": {
                "event": {
                  "id": "lm-closed",
                  "title": "Done Meeting",
                  "isScheduled": true,
                  "pollDates": ["2026-12-14"]
                }
              }
            }
            """)));

        using var http = new HttpClient(handler);
        var connector = new LettuceMeetConnector(
            http,
            new AvailabilityEngine(),
            fixedClock,
            NullLogger<LettuceMeetConnector>.Instance);

        var poll = new SyncedPoll
        {
            UserId = Guid.NewGuid(),
            Provider = PollProvider.LettuceMeet,
            PollUrl = "https://lettucemeet.com/l/lm-closed",
            ExternalPollId = "lm-closed",
            ParticipantName = "Alice"
        };

        var result = await connector.SyncAsync(new PollSyncContext(
            poll,
            new UserSettings { UserId = poll.UserId },
            null,
            (_, _) => Task.FromResult<IReadOnlyList<Interval>>([])));

        Assert.Equal(PollSyncStatus.Archived, result.Status);
    }

    [Fact]
    public async Task LettuceMeetConnector_HandlesNumericTypeAndIds_AndIsoDateTimePollTimes()
    {
        var fixedClock = new FakeClock(Instant.FromUtc(2026, 12, 10, 8, 0));
        var calls = new List<string>();

        var handler = new StubHttpMessageHandler(async req =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            calls.Add(body);

            if (body.Contains("EventQuery"))
            {
                return JsonResponse(
                    """
                    {
                      "data": {
                        "event": {
                          "id": "lm-num",
                          "title": "Team Sync",
                          "type": 0,
                          "pollStartTime": "1970-01-01T10:00:00.000Z",
                          "pollEndTime": "1970-01-01T11:30:00.000Z",
                          "timeZone": "UTC",
                          "pollDates": ["2026-12-14"],
                          "isScheduled": null,
                          "pollResponses": [
                            {
                              "id": 4242,
                              "user": {
                                "__typename": "AnonymousUser",
                                "name": "Alice",
                                "email": "alice@meetmesh.local"
                              }
                            }
                          ]
                        }
                      }
                    }
                    """);
            }

            return JsonResponse("""{ "data": { "updatePollResponse": { "pollResponse": { "id": 4242 } } } }""");
        });

        using var http = new HttpClient(handler);
        var connector = new LettuceMeetConnector(
            http,
            new AvailabilityEngine(),
            fixedClock,
            NullLogger<LettuceMeetConnector>.Instance);

        var poll = new SyncedPoll
        {
            UserId = Guid.NewGuid(),
            Provider = PollProvider.LettuceMeet,
            PollUrl = "https://lettucemeet.com/l/lm-num",
            ExternalPollId = "lm-num",
            ParticipantName = "Alice",
            ParticipantEmail = "alice@meetmesh.local",
            RespectWorkingHours = true
        };

        var settings = new UserSettings
        {
            UserId = poll.UserId,
            TimeZoneId = "UTC",
            BufferBeforeMinutes = 0,
            BufferAfterMinutes = 0,
            WeeklyWindows = UserSettings.CreateDefaultWindows()
        };

        var result = await connector.SyncAsync(new PollSyncContext(
            poll,
            settings,
            null,
            (_, _) => Task.FromResult<IReadOnlyList<Interval>>([])));

        Assert.Equal(PollSyncStatus.Synced, result.Status);
        Assert.Equal("Team Sync", result.PollTitle);
        Assert.Equal("4242", result.ExternalResponseId);
        Assert.Equal(3, result.SlotsEvaluated);
        Assert.Equal(3, result.SlotsMarkedAvailable);
        Assert.Contains("UpdatePollResponse", calls[1]);
        Assert.DoesNotContain("\"eventId\"", calls[1]);
    }

    [Fact]
    public async Task LettuceMeetConnector_Http400GraphQlSchemaError_ReturnsSchemaChanged()
    {
        var fixedClock = new FakeClock(Instant.FromUtc(2026, 12, 10, 8, 0));
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(JsonResponse(
            """{"errors":[{"message":"Cannot query field \"id\" on type \"CreatePollResponsePayload\"."}]}""",
            HttpStatusCode.BadRequest)));

        using var http = new HttpClient(handler);
        var connector = new LettuceMeetConnector(
            http,
            new AvailabilityEngine(),
            fixedClock,
            NullLogger<LettuceMeetConnector>.Instance);

        var poll = new SyncedPoll
        {
            UserId = Guid.NewGuid(),
            Provider = PollProvider.LettuceMeet,
            PollUrl = "https://lettucemeet.com/l/lm-400",
            ExternalPollId = "lm-400",
            ParticipantName = "Alice"
        };

        var result = await connector.SyncAsync(new PollSyncContext(
            poll,
            new UserSettings { UserId = poll.UserId },
            null,
            (_, _) => Task.FromResult<IReadOnlyList<Interval>>([])));

        Assert.Equal(PollSyncStatus.Failed, result.Status);
        Assert.Equal(PollSyncErrorCode.SchemaChanged, result.ErrorCode);
        Assert.False(result.IsTransientFailure);
    }

    [Fact]
    public async Task LettuceMeetConnector_UnexpectedJsonShape_ReturnsSchemaChangedNonTransient()
    {
        var fixedClock = new FakeClock(Instant.FromUtc(2026, 12, 10, 8, 0));
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(JsonResponse(
            """
            {
              "data": {
                "event": {
                  "id": "lm-bad",
                  "title": { "nested": "unexpected" }
                }
              }
            }
            """)));

        using var http = new HttpClient(handler);
        var connector = new LettuceMeetConnector(
            http,
            new AvailabilityEngine(),
            fixedClock,
            NullLogger<LettuceMeetConnector>.Instance);

        var poll = new SyncedPoll
        {
            UserId = Guid.NewGuid(),
            Provider = PollProvider.LettuceMeet,
            PollUrl = "https://lettucemeet.com/l/lm-bad",
            ExternalPollId = "lm-bad",
            ParticipantName = "Alice"
        };

        var result = await connector.SyncAsync(new PollSyncContext(
            poll,
            new UserSettings { UserId = poll.UserId },
            null,
            (_, _) => Task.FromResult<IReadOnlyList<Interval>>([])));

        Assert.Equal(PollSyncStatus.Failed, result.Status);
        Assert.Equal(PollSyncErrorCode.SchemaChanged, result.ErrorCode);
        Assert.False(result.IsTransientFailure);
    }

    [Fact]
    public async Task TimefulConnector_SpecificDates_SubmitsAvailabilityAndIfNeededForBufferOverlap()
    {
        var fixedClock = new FakeClock(Instant.FromUtc(2026, 12, 10, 8, 0));
        var requests = new List<(HttpMethod Method, string Url, string? Body, string? Cookie)>();

        var handler = new StubHttpMessageHandler(async req =>
        {
            var body = req.Content is null ? null : await req.Content.ReadAsStringAsync();
            var cookie = req.Headers.TryGetValues("Cookie", out var cookieValues)
                ? string.Join("; ", cookieValues)
                : null;
            requests.Add((req.Method, req.RequestUri!.ToString(), body, cookie));

            if (req.Method == HttpMethod.Get)
            {
                return JsonResponse(
                    """
                    {
                      "_id": "65f1a2b3c4d5e6f7a8b9c0d1",
                      "shortId": "tf-123",
                      "name": "Roadmap Sync",
                      "type": "specific_dates",
                      "duration": 2,
                      "timeIncrement": 30,
                      "dates": ["2026-12-14T09:00:00Z"],
                      "daysOnly": false,
                      "isArchived": false
                    }
                    """);
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var http = new HttpClient(handler);
        var connector = new TimefulConnector(
            http,
            new AvailabilityEngine(),
            fixedClock,
            NullLogger<TimefulConnector>.Instance);

        var poll = new SyncedPoll
        {
            UserId = Guid.NewGuid(),
            Provider = PollProvider.Timeful,
            PollUrl = "https://timeful.app/e/tf-123",
            ExternalPollId = "tf-123",
            ParticipantName = "Alice",
            ParticipantEmail = "alice@meetmesh.local",
            RespectWorkingHours = true,
            MarkBufferOverlapAsMaybe = true
        };

        var settings = new UserSettings
        {
            UserId = poll.UserId,
            TimeZoneId = "UTC",
            BufferBeforeMinutes = 15,
            BufferAfterMinutes = 15,
            WeeklyWindows = UserSettings.CreateDefaultWindows()
        };

        // Busy 09:30-10:00 UTC with 15m buffers expands to 09:15-10:15 UTC:
        // 09:00-09:30 -> BufferConflict -> ifNeeded
        // 09:30-10:00 -> BusyConflict -> omitted
        // 10:00-10:30 -> BufferConflict -> ifNeeded
        // 10:30-11:00 -> Available -> availability
        var busy = new[]
        {
            new Interval(Instant.FromUtc(2026, 12, 14, 9, 30), Instant.FromUtc(2026, 12, 14, 10, 0))
        };

        var result = await connector.SyncAsync(new PollSyncContext(
            poll,
            settings,
            null,
            (_, _) => Task.FromResult<IReadOnlyList<Interval>>(busy)));

        Assert.Equal(PollSyncStatus.Synced, result.Status);
        Assert.Equal("Roadmap Sync", result.PollTitle);
        Assert.Equal("guest:Alice", result.ExternalResponseId);
        Assert.Equal(4, result.SlotsEvaluated);
        Assert.Equal(1, result.SlotsMarkedAvailable);
        Assert.Equal(2, result.SlotsMarkedMaybe);
        Assert.Equal(2, requests.Count);
        Assert.Equal("https://timeful.app/api/events/tf-123", requests[0].Url);
        Assert.Null(requests[0].Cookie);
        Assert.Equal("https://timeful.app/api/events/65f1a2b3c4d5e6f7a8b9c0d1/response", requests[1].Url);

        using var posted = System.Text.Json.JsonDocument.Parse(requests[1].Body!);
        Assert.True(posted.RootElement.GetProperty("guest").GetBoolean());
        Assert.Equal("Alice", posted.RootElement.GetProperty("name").GetString());
        Assert.Equal("alice@meetmesh.local", posted.RootElement.GetProperty("email").GetString());
        var avail = posted.RootElement.GetProperty("availability").EnumerateArray().Select(e => e.GetString()).ToList();
        var ifNeeded = posted.RootElement.GetProperty("ifNeeded").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(["2026-12-14T10:30:00Z"], avail);
        Assert.Equal(["2026-12-14T09:00:00Z", "2026-12-14T10:00:00Z"], ifNeeded);
    }

    [Fact]
    public async Task TimefulConnector_HasSpecificTimes_EvaluatesExplicitSlotListWithDefault15MinIncrement()
    {
        var fixedClock = new FakeClock(Instant.FromUtc(2026, 12, 10, 8, 0));
        string? postedBody = null;

        var handler = new StubHttpMessageHandler(async req =>
        {
            if (req.Method == HttpMethod.Get)
            {
                return JsonResponse(
                    """
                    {
                      "_id": "tf-specific",
                      "name": "Office Hours",
                      "type": "specific_dates",
                      "duration": 0,
                      "hasSpecificTimes": true,
                      "dates": ["2026-12-14T09:00:00Z"],
                      "times": ["2026-12-14T09:00:00Z", "2026-12-14T14:15:00Z"]
                    }
                    """);
            }

            postedBody = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var http = new HttpClient(handler);
        var connector = new TimefulConnector(
            http,
            new AvailabilityEngine(),
            fixedClock,
            NullLogger<TimefulConnector>.Instance);

        var poll = new SyncedPoll
        {
            UserId = Guid.NewGuid(),
            Provider = PollProvider.Timeful,
            PollUrl = "https://timeful.app/e/tf-specific",
            ExternalPollId = "tf-specific",
            ParticipantName = "Alice",
            RespectWorkingHours = true
        };

        var settings = new UserSettings
        {
            UserId = poll.UserId,
            TimeZoneId = "UTC",
            BufferBeforeMinutes = 0,
            BufferAfterMinutes = 0,
            WeeklyWindows = UserSettings.CreateDefaultWindows()
        };

        var busy = new[]
        {
            new Interval(Instant.FromUtc(2026, 12, 14, 14, 0), Instant.FromUtc(2026, 12, 14, 14, 30))
        };

        var result = await connector.SyncAsync(new PollSyncContext(
            poll,
            settings,
            null,
            (_, _) => Task.FromResult<IReadOnlyList<Interval>>(busy)));

        Assert.Equal(PollSyncStatus.Synced, result.Status);
        Assert.Equal(2, result.SlotsEvaluated);
        Assert.Equal(1, result.SlotsMarkedAvailable);

        using var posted = System.Text.Json.JsonDocument.Parse(postedBody!);
        var avail = posted.RootElement.GetProperty("availability").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(["2026-12-14T09:00:00Z"], avail);
    }

    [Fact]
    public async Task TimefulConnector_DaysOnly_EvaluatesConfiguredWorkingWindowAndSubmitsUtcMidnight()
    {
        var fixedClock = new FakeClock(Instant.FromUtc(2026, 12, 10, 8, 0));
        string? postedBody = null;

        var handler = new StubHttpMessageHandler(async req =>
        {
            if (req.Method == HttpMethod.Get)
            {
                return JsonResponse(
                    """
                    {
                      "_id": "tf-days",
                      "name": "Offsite Day",
                      "type": "specific_dates",
                      "duration": 0,
                      "daysOnly": true,
                      "dates": [
                        "2026-12-14T00:00:00Z",
                        "2026-12-15T00:00:00Z",
                        "2026-12-19T00:00:00Z"
                      ]
                    }
                    """);
            }

            postedBody = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var http = new HttpClient(handler);
        var connector = new TimefulConnector(
            http,
            new AvailabilityEngine(),
            fixedClock,
            NullLogger<TimefulConnector>.Instance);

        var poll = new SyncedPoll
        {
            UserId = Guid.NewGuid(),
            Provider = PollProvider.Timeful,
            PollUrl = "https://timeful.app/e/tf-days",
            ExternalPollId = "tf-days",
            ParticipantName = "Alice",
            RespectWorkingHours = true
        };

        // Custom working hours 08:00-16:00 UTC Mon-Fri (Saturday 2026-12-19 disabled)
        var windows = UserSettings.CreateDefaultWindows();
        foreach (var w in windows.Where(w => w.Enabled))
        {
            w.StartTime = "08:00";
            w.EndTime = "16:00";
        }

        var settings = new UserSettings
        {
            UserId = poll.UserId,
            TimeZoneId = "UTC",
            BufferBeforeMinutes = 0,
            BufferAfterMinutes = 0,
            WeeklyWindows = windows
        };

        // Busy on Monday 2026-12-14 11:00-12:00 UTC -> Monday blocked, Tuesday free, Saturday outside working hours
        var busy = new[]
        {
            new Interval(Instant.FromUtc(2026, 12, 14, 11, 0), Instant.FromUtc(2026, 12, 14, 12, 0))
        };

        var result = await connector.SyncAsync(new PollSyncContext(
            poll,
            settings,
            null,
            (_, _) => Task.FromResult<IReadOnlyList<Interval>>(busy)));

        Assert.Equal(PollSyncStatus.Synced, result.Status);
        Assert.Equal(3, result.SlotsEvaluated);
        Assert.Equal(1, result.SlotsMarkedAvailable);

        using var posted = System.Text.Json.JsonDocument.Parse(postedBody!);
        var avail = posted.RootElement.GetProperty("availability").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(["2026-12-15T00:00:00Z"], avail);
    }

    [Fact]
    public async Task TimefulConnector_GuestRename_CallsRenameUserBeforeSubmittingResponse()
    {
        var fixedClock = new FakeClock(Instant.FromUtc(2026, 12, 10, 8, 0));
        var calls = new List<(string Url, string? Body)>();

        var handler = new StubHttpMessageHandler(async req =>
        {
            var body = req.Content is null ? null : await req.Content.ReadAsStringAsync();
            calls.Add((req.RequestUri!.ToString(), body));

            if (req.Method == HttpMethod.Get)
            {
                return JsonResponse(
                    """
                    {
                      "_id": "tf-rename",
                      "name": "Sprint Planning",
                      "type": "specific_dates",
                      "duration": 1,
                      "timeIncrement": 30,
                      "dates": ["2026-12-14T10:00:00Z"]
                    }
                    """);
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var http = new HttpClient(handler);
        var connector = new TimefulConnector(
            http,
            new AvailabilityEngine(),
            fixedClock,
            NullLogger<TimefulConnector>.Instance);

        var poll = new SyncedPoll
        {
            UserId = Guid.NewGuid(),
            Provider = PollProvider.Timeful,
            PollUrl = "https://timeful.app/e/tf-rename",
            ExternalPollId = "tf-rename",
            ParticipantName = "Alice New",
            ExternalResponseId = "guest:Alice Old",
            RespectWorkingHours = true
        };

        var settings = new UserSettings
        {
            UserId = poll.UserId,
            TimeZoneId = "UTC",
            BufferBeforeMinutes = 0,
            BufferAfterMinutes = 0,
            WeeklyWindows = UserSettings.CreateDefaultWindows()
        };

        var result = await connector.SyncAsync(new PollSyncContext(
            poll,
            settings,
            null,
            (_, _) => Task.FromResult<IReadOnlyList<Interval>>([])));

        Assert.Equal(PollSyncStatus.Synced, result.Status);
        Assert.Equal("guest:Alice New", result.ExternalResponseId);
        Assert.Equal(3, calls.Count);
        Assert.Equal("https://timeful.app/api/events/tf-rename/rename-user", calls[1].Url);
        Assert.Contains("\"oldName\":\"Alice Old\"", calls[1].Body);
        Assert.Contains("\"newName\":\"Alice New\"", calls[1].Body);
        Assert.Equal("https://timeful.app/api/events/tf-rename/response", calls[2].Url);
    }

    [Fact]
    public async Task TimefulConnector_GuestRenameCollision_ReturnsActionRequiredWithoutOverwriting()
    {
        var fixedClock = new FakeClock(Instant.FromUtc(2026, 12, 10, 8, 0));
        var postResponseCalled = false;

        var handler = new StubHttpMessageHandler(req =>
        {
            if (req.Method == HttpMethod.Get)
            {
                return Task.FromResult(JsonResponse(
                    """
                    {
                      "_id": "tf-rename-conflict",
                      "name": "Sprint Planning",
                      "type": "specific_dates",
                      "duration": 1,
                      "timeIncrement": 30,
                      "dates": ["2026-12-14T10:00:00Z"]
                    }
                    """));
            }

            if (req.RequestUri!.AbsolutePath.EndsWith("/rename-user"))
            {
                return Task.FromResult(JsonResponse(
                    """{"error":"A guest with this name already exists for this event"}""",
                    HttpStatusCode.BadRequest));
            }

            postResponseCalled = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        using var http = new HttpClient(handler);
        var connector = new TimefulConnector(
            http,
            new AvailabilityEngine(),
            fixedClock,
            NullLogger<TimefulConnector>.Instance);

        var poll = new SyncedPoll
        {
            UserId = Guid.NewGuid(),
            Provider = PollProvider.Timeful,
            PollUrl = "https://timeful.app/e/tf-rename-conflict",
            ExternalPollId = "tf-rename-conflict",
            ParticipantName = "Bob",
            ExternalResponseId = "guest:Alice",
            RespectWorkingHours = true
        };

        var result = await connector.SyncAsync(new PollSyncContext(
            poll,
            new UserSettings { UserId = poll.UserId, TimeZoneId = "UTC", WeeklyWindows = UserSettings.CreateDefaultWindows() },
            null,
            (_, _) => Task.FromResult<IReadOnlyList<Interval>>([])));

        Assert.Equal(PollSyncStatus.ActionRequired, result.Status);
        Assert.False(postResponseCalled);
    }

    [Fact]
    public async Task TimefulConnector_WithSessionCookie_SendsCookieAndGuestFalse()
    {
        var fixedClock = new FakeClock(Instant.FromUtc(2026, 12, 10, 8, 0));
        string? seenCookie = null;
        string? postedBody = null;

        var handler = new StubHttpMessageHandler(async req =>
        {
            if (req.Headers.TryGetValues("Cookie", out var values))
            {
                seenCookie = string.Join("; ", values);
            }

            if (req.Method == HttpMethod.Get)
            {
                return JsonResponse(
                    """
                    {
                      "_id": "tf-auth",
                      "name": "Private Sync",
                      "type": "specific_dates",
                      "duration": 1,
                      "timeIncrement": 60,
                      "dates": ["2026-12-14T10:00:00Z"]
                    }
                    """);
            }

            postedBody = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var http = new HttpClient(handler);
        var connector = new TimefulConnector(
            http,
            new AvailabilityEngine(),
            fixedClock,
            NullLogger<TimefulConnector>.Instance);

        var poll = new SyncedPoll
        {
            UserId = Guid.NewGuid(),
            Provider = PollProvider.Timeful,
            PollUrl = "https://timeful.app/e/tf-auth",
            ExternalPollId = "tf-auth",
            ParticipantName = "Alice",
            RespectWorkingHours = true
        };

        var result = await connector.SyncAsync(new PollSyncContext(
            poll,
            new UserSettings { UserId = poll.UserId, TimeZoneId = "UTC", WeeklyWindows = UserSettings.CreateDefaultWindows() },
            "my-secret-session-value",
            (_, _) => Task.FromResult<IReadOnlyList<Interval>>([])));

        Assert.Equal(PollSyncStatus.Synced, result.Status);
        Assert.Equal("session", result.ExternalResponseId);
        Assert.Equal("session=my-secret-session-value", seenCookie);

        using var posted = System.Text.Json.JsonDocument.Parse(postedBody!);
        Assert.False(posted.RootElement.GetProperty("guest").GetBoolean());
        Assert.False(posted.RootElement.TryGetProperty("name", out _));
    }

    [Theory]
    [InlineData("""{"_id":"tf-1","name":"Done","isArchived":true,"dates":["2026-12-14T10:00:00Z"]}""")]
    [InlineData("""{"_id":"tf-2","name":"Booked","scheduledEvent":{"startDate":"2026-12-14T10:00:00Z"},"dates":["2026-12-14T10:00:00Z"]}""")]
    [InlineData("""{"_id":"tf-3","name":"Past","type":"specific_dates","duration":1,"dates":["2026-12-01T10:00:00Z"]}""")]
    public async Task TimefulConnector_ArchivedScheduledOrPastEvent_ReturnsArchived(string eventJson)
    {
        var fixedClock = new FakeClock(Instant.FromUtc(2026, 12, 10, 8, 0));
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(JsonResponse(eventJson)));

        using var http = new HttpClient(handler);
        var connector = new TimefulConnector(
            http,
            new AvailabilityEngine(),
            fixedClock,
            NullLogger<TimefulConnector>.Instance);

        var poll = new SyncedPoll
        {
            UserId = Guid.NewGuid(),
            Provider = PollProvider.Timeful,
            PollUrl = "https://timeful.app/e/tf-arch",
            ExternalPollId = "tf-arch",
            ParticipantName = "Alice"
        };

        var result = await connector.SyncAsync(new PollSyncContext(
            poll,
            new UserSettings { UserId = poll.UserId },
            null,
            (_, _) => Task.FromResult<IReadOnlyList<Interval>>([])));

        Assert.Equal(PollSyncStatus.Archived, result.Status);
    }

    [Theory]
    [InlineData("""{"_id":"tf-dow","name":"Weekly","type":"dow","duration":2,"dates":["2018-06-18T09:00:00Z"]}""")]
    [InlineData("""{"_id":"tf-grp","name":"Team","type":"group","duration":2,"dates":["2018-06-18T09:00:00Z"]}""")]
    [InlineData("""{"_id":"tf-su","name":"SignUp","type":"specific_dates","isSignUpForm":true,"duration":2,"dates":["2026-12-14T09:00:00Z"]}""")]
    public async Task TimefulConnector_UnsupportedPollKinds_ReturnNonTransientSchemaChanged(string eventJson)
    {
        var fixedClock = new FakeClock(Instant.FromUtc(2026, 12, 10, 8, 0));
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(JsonResponse(eventJson)));

        using var http = new HttpClient(handler);
        var connector = new TimefulConnector(
            http,
            new AvailabilityEngine(),
            fixedClock,
            NullLogger<TimefulConnector>.Instance);

        var poll = new SyncedPoll
        {
            UserId = Guid.NewGuid(),
            Provider = PollProvider.Timeful,
            PollUrl = "https://timeful.app/e/tf-unsup",
            ExternalPollId = "tf-unsup",
            ParticipantName = "Alice"
        };

        var result = await connector.SyncAsync(new PollSyncContext(
            poll,
            new UserSettings { UserId = poll.UserId },
            null,
            (_, _) => Task.FromResult<IReadOnlyList<Interval>>([])));

        Assert.Equal(PollSyncStatus.Failed, result.Status);
        Assert.Equal(PollSyncErrorCode.SchemaChanged, result.ErrorCode);
        Assert.False(result.IsTransientFailure);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, PollSyncStatus.Failed, PollSyncErrorCode.PollNotFound, false)]
    [InlineData(HttpStatusCode.Unauthorized, PollSyncStatus.ActionRequired, PollSyncErrorCode.AuthRequired, false)]
    [InlineData(HttpStatusCode.TooManyRequests, PollSyncStatus.Failed, PollSyncErrorCode.RateLimited, true)]
    public async Task TimefulConnector_HttpErrors_ClassifyCorrectly(
        HttpStatusCode statusCode,
        PollSyncStatus expectedStatus,
        PollSyncErrorCode expectedErrorCode,
        bool expectedTransient)
    {
        var fixedClock = new FakeClock(Instant.FromUtc(2026, 12, 10, 8, 0));
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(JsonResponse("""{"error":"test-error"}""", statusCode)));

        using var http = new HttpClient(handler);
        var connector = new TimefulConnector(
            http,
            new AvailabilityEngine(),
            fixedClock,
            NullLogger<TimefulConnector>.Instance);

        var poll = new SyncedPoll
        {
            UserId = Guid.NewGuid(),
            Provider = PollProvider.Timeful,
            PollUrl = "https://timeful.app/e/tf-err",
            ExternalPollId = "tf-err",
            ParticipantName = "Alice"
        };

        var result = await connector.SyncAsync(new PollSyncContext(
            poll,
            new UserSettings { UserId = poll.UserId },
            null,
            (_, _) => Task.FromResult<IReadOnlyList<Interval>>([])));

        Assert.Equal(expectedStatus, result.Status);
        Assert.Equal(expectedErrorCode, result.ErrorCode);
        Assert.Equal(expectedTransient, result.IsTransientFailure);
    }

    [Fact]
    public async Task TimefulConnector_MalformedJson_ReturnsSchemaChangedNonTransient()
    {
        var fixedClock = new FakeClock(Instant.FromUtc(2026, 12, 10, 8, 0));
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(JsonResponse("{not-valid-json")));

        using var http = new HttpClient(handler);
        var connector = new TimefulConnector(
            http,
            new AvailabilityEngine(),
            fixedClock,
            NullLogger<TimefulConnector>.Instance);

        var poll = new SyncedPoll
        {
            UserId = Guid.NewGuid(),
            Provider = PollProvider.Timeful,
            PollUrl = "https://timeful.app/e/tf-bad-json",
            ExternalPollId = "tf-bad-json",
            ParticipantName = "Alice"
        };

        var result = await connector.SyncAsync(new PollSyncContext(
            poll,
            new UserSettings { UserId = poll.UserId },
            null,
            (_, _) => Task.FromResult<IReadOnlyList<Interval>>([])));

        Assert.Equal(PollSyncStatus.Failed, result.Status);
        Assert.Equal(PollSyncErrorCode.SchemaChanged, result.ErrorCode);
        Assert.False(result.IsTransientFailure);
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class FakeClock(Instant now) : IClock
    {
        public Instant GetCurrentInstant() => now;
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request);
    }
}
