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

            return JsonResponse("""{ "data": { "createPollResponse": { "id": "resp-999" } } }""");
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
