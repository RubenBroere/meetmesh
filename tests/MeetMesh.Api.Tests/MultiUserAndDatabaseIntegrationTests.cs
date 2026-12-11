using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MeetMesh.Api.Auth;
using MeetMesh.Core.Data;
using MeetMesh.Core.Entities;
using MeetMesh.Core.Security;
using MeetMesh.SyncWorker.Jobs;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NodaTime;
using Npgsql;
using Xunit;

namespace MeetMesh.Api.Tests;

public sealed class MultiUserAndDatabaseIntegrationTests(MeetMeshWebApplicationFactory factory)
    : IClassFixture<MeetMeshWebApplicationFactory>
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    [Fact]
    public async Task HealthEndpoint_ReturnsHealthyWithPostgres17()
    {
        using var client = factory.CreateClient();
        var response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal("Healthy", text);
    }

    [Fact]
    public async Task HangfireDashboard_AllowsKeycloakAdmin_DeniesRegularHostAndAnonymous()
    {
        using var anonClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var bobClient = factory.CreateAuthenticatedClient("bob");
        using var aliceClient = factory.CreateAuthenticatedClient("alice");

        var anonResp = await anonClient.GetAsync("/hangfire");
        Assert.Equal(HttpStatusCode.Unauthorized, anonResp.StatusCode);

        var bobResp = await bobClient.GetAsync("/hangfire");
        Assert.Equal(HttpStatusCode.Forbidden, bobResp.StatusCode);

        var aliceResp = await aliceClient.GetAsync("/hangfire");
        Assert.Equal(HttpStatusCode.OK, aliceResp.StatusCode);
    }

    [Fact]
    public async Task BookingsExclusionConstraint_PreventsDoubleBookingSameHost_AllowsDifferentHostsAndCancelled()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeetMeshDbContext>();
        var now = SystemClock.Instance.GetCurrentInstant();

        var hostA = new User
        {
            KeycloakSubject = $"excl-host-a-{Guid.NewGuid():N}",
            Email = $"hosta-{Guid.NewGuid():N}@meetmesh.local",
            DisplayName = "Host A",
            CreatedAt = now
        };
        var hostB = new User
        {
            KeycloakSubject = $"excl-host-b-{Guid.NewGuid():N}",
            Email = $"hostb-{Guid.NewGuid():N}@meetmesh.local",
            DisplayName = "Host B",
            CreatedAt = now
        };
        db.Users.AddRange(hostA, hostB);

        var linkA = new BookingLink { User = hostA, Slug = $"slug-a-{Guid.NewGuid():N}", Title = "30m", CreatedAt = now };
        var linkB = new BookingLink { User = hostB, Slug = $"slug-b-{Guid.NewGuid():N}", Title = "30m", CreatedAt = now };
        db.BookingLinks.AddRange(linkA, linkB);
        await db.SaveChangesAsync();

        var slot1 = new Interval(Instant.FromUtc(2026, 12, 20, 10, 0), Instant.FromUtc(2026, 12, 20, 10, 30));
        var overlappingSlot = new Interval(Instant.FromUtc(2026, 12, 20, 10, 15), Instant.FromUtc(2026, 12, 20, 10, 45));

        db.Bookings.Add(new Booking
        {
            UserId = hostA.Id,
            BookingLinkId = linkA.Id,
            GuestName = "Guest 1",
            GuestEmail = "g1@example.com",
            DurationMinutes = 30,
            TimeSlot = slot1,
            Status = BookingStatus.Confirmed,
            CreatedAt = now
        });
        await db.SaveChangesAsync();

        // 1. Overlapping booking for DIFFERENT host (hostB) must succeed
        db.Bookings.Add(new Booking
        {
            UserId = hostB.Id,
            BookingLinkId = linkB.Id,
            GuestName = "Guest B",
            GuestEmail = "gb@example.com",
            DurationMinutes = 30,
            TimeSlot = overlappingSlot,
            Status = BookingStatus.Confirmed,
            CreatedAt = now
        });
        await db.SaveChangesAsync();

        // 2. Overlapping CANCELLED booking for hostA must succeed
        db.Bookings.Add(new Booking
        {
            UserId = hostA.Id,
            BookingLinkId = linkA.Id,
            GuestName = "Cancelled Guest",
            GuestEmail = "cancel@example.com",
            DurationMinutes = 30,
            TimeSlot = overlappingSlot,
            Status = BookingStatus.Cancelled,
            CreatedAt = now
        });
        await db.SaveChangesAsync();

        // 3. Overlapping CONFIRMED booking for hostA must violate PostgreSQL exclusion constraint 23P01
        db.Bookings.Add(new Booking
        {
            UserId = hostA.Id,
            BookingLinkId = linkA.Id,
            GuestName = "Double Book Guest",
            GuestEmail = "double@example.com",
            DurationMinutes = 30,
            TimeSlot = overlappingSlot,
            Status = BookingStatus.Confirmed,
            CreatedAt = now
        });

        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        var pgEx = Assert.IsType<PostgresException>(ex.InnerException);
        Assert.Equal("23P01", pgEx.SqlState);
        Assert.Equal("ex_bookings_user_interval_no_overlap", pgEx.ConstraintName);
    }

    [Fact]
    public async Task UrlCalendarSubscription_MultiUserIsolation_PollSyncLifecycle_AndGoogleWebhook()
    {
        using var alice = factory.CreateAuthenticatedClient("alice");
        using var bob = factory.CreateAuthenticatedClient("bob");
        using var anon = factory.CreateClient();

        // Serve a real RFC 5545 .ics calendar feed over local HTTP for end-to-end testing
        var tomorrow = SystemClock.Instance.GetCurrentInstant().InUtc().Date.PlusDays(1);
        var dtStart = $"{tomorrow.Year:D4}{tomorrow.Month:D2}{tomorrow.Day:D2}T100000Z";
        var dtEnd = $"{tomorrow.Year:D4}{tomorrow.Month:D2}{tomorrow.Day:D2}T110000Z";
        var icsBody = $"""
            BEGIN:VCALENDAR
            VERSION:2.0
            PRODID:-//MeetMesh//IntegrationTest//EN
            BEGIN:VEVENT
            UID:test-busy-1@meetmesh.local
            DTSTART:{dtStart}
            DTEND:{dtEnd}
            SUMMARY:Team Standup
            TRANSP:OPAQUE
            STATUS:CONFIRMED
            END:VEVENT
            END:VCALENDAR
            """;

        await using var icsServer = new LocalIcsFeedServer(icsBody);

        // Alice subscribes to the URL calendar
        var subResp = await alice.PostAsJsonAsync("/api/calendars/subscriptions", new
        {
            name = "Alice Work ICS",
            feedUrl = icsServer.FeedUrl
        });
        Assert.Equal(HttpStatusCode.Created, subResp.StatusCode);
        var subJson = await subResp.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
        var subId = subJson.GetProperty("id").GetGuid();
        Assert.Equal(1, subJson.GetProperty("lastEventCount").GetInt32());

        // Verify Bob cannot see or manage Alice's URL calendar subscription
        var bobCalSummary = await bob.GetFromJsonAsync<JsonElement>("/api/calendars", JsonOpts);
        Assert.Empty(bobCalSummary.GetProperty("subscriptions").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await bob.PostAsync($"/api/calendars/subscriptions/{subId}/sync", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.DeleteAsync($"/api/calendars/subscriptions/{subId}")).StatusCode);

        // Alice adds 3 polls exercised against the test-only TestPollConnector in MeetMeshWebApplicationFactory
        var okPollResp = await alice.PostAsJsonAsync("/api/polls", new
        {
            pollUrl = "https://lettucemeet.com/l/int-test-ok-1",
            respectWorkingHours = false
        });
        Assert.Equal(HttpStatusCode.Created, okPollResp.StatusCode);
        var okPollId = (await okPollResp.Content.ReadFromJsonAsync<JsonElement>(JsonOpts)).GetProperty("id").GetGuid();

        var errPollResp = await alice.PostAsJsonAsync("/api/polls", new
        {
            pollUrl = "https://datumprikker.nl/p/simulate-error-1",
            respectWorkingHours = true,
            markBufferOverlapAsMaybe = true
        });
        Assert.Equal(HttpStatusCode.Created, errPollResp.StatusCode);
        var errPollId = (await errPollResp.Content.ReadFromJsonAsync<JsonElement>(JsonOpts)).GetProperty("id").GetGuid();

        var expPollResp = await alice.PostAsJsonAsync("/api/polls", new
        {
            pollUrl = "https://lettucemeet.com/l/simulate-expired-1",
            respectWorkingHours = true
        });
        Assert.Equal(HttpStatusCode.Created, expPollResp.StatusCode);
        var expPollId = (await expPollResp.Content.ReadFromJsonAsync<JsonElement>(JsonOpts)).GetProperty("id").GetGuid();

        var timefulPollResp = await alice.PostAsJsonAsync("/api/polls", new
        {
            pollUrl = "https://timeful.app/e/int-test-tf-1",
            respectWorkingHours = false,
            markBufferOverlapAsMaybe = true
        });
        Assert.Equal(HttpStatusCode.Created, timefulPollResp.StatusCode);
        var timefulPollId = (await timefulPollResp.Content.ReadFromJsonAsync<JsonElement>(JsonOpts)).GetProperty("id").GetGuid();

        // Execute sync jobs directly against Alice's REAL subscribed ICS feed
        using (var scope = factory.Services.CreateScope())
        {
            var job = scope.ServiceProvider.GetRequiredService<IPollSyncJob>();
            await job.SyncPollAsync(okPollId);
            await job.SyncPollAsync(errPollId);
            await job.SyncPollAsync(expPollId);
            await job.SyncPollAsync(timefulPollId);
        }

        // Verify Alice sees Synced (with 10:00–11:00 UTC busy event + default 15m buffers excluding overlapping slots), Failed, Archived, and Timeful with Maybe slots
        var alicePolls = await alice.GetFromJsonAsync<List<JsonElement>>("/api/polls?includeArchived=true", JsonOpts);
        Assert.NotNull(alicePolls);
        var syncedPoll = alicePolls!.First(p => p.GetProperty("id").GetGuid() == okPollId);
        Assert.Equal("Synced", syncedPoll.GetProperty("syncStatus").GetString());
        var latestAttempt = syncedPoll.GetProperty("latestAttempt");
        Assert.Equal(4, latestAttempt.GetProperty("slotsEvaluated").GetInt32());
        Assert.Equal(1, latestAttempt.GetProperty("slotsMarkedAvailable").GetInt32());
        var timefulPoll = alicePolls.First(p => p.GetProperty("id").GetGuid() == timefulPollId);
        Assert.Equal("Timeful", timefulPoll.GetProperty("provider").GetString());
        Assert.True(timefulPoll.GetProperty("markBufferOverlapAsMaybe").GetBoolean());
        Assert.Equal("Synced", timefulPoll.GetProperty("syncStatus").GetString());
        var tfAttempt = timefulPoll.GetProperty("latestAttempt");
        Assert.Equal(4, tfAttempt.GetProperty("slotsEvaluated").GetInt32());
        Assert.Equal(1, tfAttempt.GetProperty("slotsMarkedAvailable").GetInt32());
        Assert.Equal(2, tfAttempt.GetProperty("slotsMarkedMaybe").GetInt32());
        Assert.Equal("Failed", alicePolls.First(p => p.GetProperty("id").GetGuid() == errPollId).GetProperty("syncStatus").GetString());
        Assert.Equal("Archived", alicePolls.First(p => p.GetProperty("id").GetGuid() == expPollId).GetProperty("syncStatus").GetString());

        // Verify strict multi-user isolation on polls for Bob
        var bobPolls = await bob.GetFromJsonAsync<List<JsonElement>>("/api/polls?includeArchived=true", JsonOpts);
        Assert.NotNull(bobPolls);
        Assert.DoesNotContain(bobPolls!, p => p.GetProperty("id").GetGuid() == okPollId);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"/api/polls/{okPollId}/attempts")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.PostAsync($"/api/polls/{okPollId}/sync", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.DeleteAsync($"/api/polls/{okPollId}")).StatusCode);

        // Verify Google Calendar Webhook security + trigger against a persisted MonitoredCalendar row
        var channelId = $"test-ch-{Guid.NewGuid():N}";
        var channelToken = $"secret-tok-{Guid.NewGuid():N}";
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MeetMeshDbContext>();
            var protector = scope.ServiceProvider.GetRequiredService<ITokenProtector>();
            var aliceUser = await db.Users.FirstAsync(u => u.KeycloakSubject == "kc-sub-alice");
            var now = SystemClock.Instance.GetCurrentInstant();

            var conn = new UserConnection
            {
                UserId = aliceUser.Id,
                GoogleEmail = aliceUser.Email,
                EncryptedRefreshToken = protector.Protect("test-refresh-token"),
                ConnectedAt = now,
                UpdatedAt = now
            };
            conn.MonitoredCalendars.Add(new MonitoredCalendar
            {
                UserConnection = conn,
                GoogleCalendarId = "primary",
                Summary = "Primary",
                IsPrimary = true,
                IsEnabled = true,
                WebhookChannelId = channelId,
                WebhookResourceId = "res-1",
                WebhookChannelToken = channelToken,
                WebhookExpiresAt = now + Duration.FromDays(7)
            });
            db.UserConnections.Add(conn);
            await db.SaveChangesAsync();
        }

        // Bad token -> 401
        using var badReq = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/google");
        badReq.Headers.Add("X-Goog-Channel-ID", channelId);
        badReq.Headers.Add("X-Goog-Channel-Token", "wrong-token");
        badReq.Headers.Add("X-Goog-Resource-State", "exists");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.SendAsync(badReq)).StatusCode);

        // Valid 'sync' ping -> 200
        using var syncReq = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/google");
        syncReq.Headers.Add("X-Goog-Channel-ID", channelId);
        syncReq.Headers.Add("X-Goog-Channel-Token", channelToken);
        syncReq.Headers.Add("X-Goog-Resource-State", "sync");
        Assert.Equal(HttpStatusCode.OK, (await anon.SendAsync(syncReq)).StatusCode);

        // Valid 'exists' push -> 200 and re-queues Alice's active polls (not archived)
        using var existsReq = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/google");
        existsReq.Headers.Add("X-Goog-Channel-ID", channelId);
        existsReq.Headers.Add("X-Goog-Channel-Token", channelToken);
        existsReq.Headers.Add("X-Goog-Resource-State", "exists");
        var existsResp = await anon.SendAsync(existsReq);
        Assert.Equal(HttpStatusCode.OK, existsResp.StatusCode);
        var existsBody = await existsResp.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
        Assert.True(existsBody.GetProperty("enqueued").GetInt32() >= 2);
    }

    [Fact]
    public async Task UpsertUserAsync_RelinksVerifiedEmailOnSubjectChange_AndRejectsUnverifiedRelink()
    {
        var token = Guid.NewGuid().ToString("N");
        var email = $"relink-{token}@meetmesh.local";
        var originalSub = $"kc-sub-old-{token}";
        var newSub = $"kc-sub-new-{token}";
        var unverifiedSub = $"kc-sub-unverified-{token}";

        Guid originalUserId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MeetMeshDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<IClock>();

            var created = await KeycloakAuthExtensions.UpsertUserAsync(
                db, clock, originalSub, email, "Original Name", emailVerified: true);
            originalUserId = created.Id;
        }

        // Simulate Keycloak restart/recreation with a new subject UUID and verified email (different casing)
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MeetMeshDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<IClock>();

            var relinked = await KeycloakAuthExtensions.UpsertUserAsync(
                db, clock, newSub, email.ToUpperInvariant(), "Updated Name", emailVerified: true);

            Assert.Equal(originalUserId, relinked.Id);
            Assert.Equal(newSub, relinked.KeycloakSubject);
            Assert.Equal(email, relinked.Email);
            Assert.Equal("Updated Name", relinked.DisplayName);
            Assert.NotNull(relinked.Settings);
        }

        // Unverified email with a different subject must NOT take over the existing account
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MeetMeshDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<IClock>();

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                KeycloakAuthExtensions.UpsertUserAsync(
                    db, clock, unverifiedSub, email, "Attacker", emailVerified: false));

            var persisted = await db.Users.SingleAsync(u => u.Id == originalUserId);
            Assert.Equal(newSub, persisted.KeycloakSubject);
        }
    }

    [Fact]
    public async Task UpsertUserAsync_HandlesConcurrentFirstLogin_WithoutUniqueConstraintError()
    {
        var token = Guid.NewGuid().ToString("N");
        var sub = $"kc-sub-race-{token}";
        var email = $"race-{token}@meetmesh.local";

        async Task<Guid> RunUpsertAsync()
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MeetMeshDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<IClock>();
            var user = await KeycloakAuthExtensions.UpsertUserAsync(
                db, clock, sub, email, "Race User", emailVerified: true);
            return user.Id;
        }

        var results = await Task.WhenAll(RunUpsertAsync(), RunUpsertAsync());
        Assert.Equal(results[0], results[1]);
    }

    private sealed class LocalIcsFeedServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loopTask;

        public string FeedUrl { get; }

        public LocalIcsFeedServer(string icsContent)
        {
            var port = GetFreePort();
            var prefix = $"http://127.0.0.1:{port}/";
            FeedUrl = $"{prefix}calendar.ics";
            _listener.Prefixes.Add(prefix);
            _listener.Start();

            var bytes = Encoding.UTF8.GetBytes(icsContent);
            _loopTask = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    try
                    {
                        var ctx = await _listener.GetContextAsync().WaitAsync(_cts.Token);
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentType = "text/calendar; charset=utf-8";
                        ctx.Response.ContentLength64 = bytes.Length;
                        await ctx.Response.OutputStream.WriteAsync(bytes, _cts.Token);
                        ctx.Response.Close();
                    }
                    catch
                    {
                        break;
                    }
                }
            });
        }

        private static int GetFreePort()
        {
            using var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            return ((IPEndPoint)socket.LocalEndpoint).Port;
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            _listener.Close();
            try { await _loopTask; } catch { }
            _cts.Dispose();
        }
    }
}
