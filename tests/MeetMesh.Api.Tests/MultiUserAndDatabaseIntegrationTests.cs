using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MeetMesh.Core.Data;
using MeetMesh.Core.Entities;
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
    public async Task MultiUserIsolation_AndPollSyncLifecycle_AndGoogleWebhook()
    {
        using var alice = factory.CreateAuthenticatedClient("alice");
        using var bob = factory.CreateAuthenticatedClient("bob");
        using var anon = factory.CreateClient();

        // Connect Alice's mock Google Calendar
        var connectResp = await alice.PostAsync("/api/calendars/connect", null);
        Assert.Equal(HttpStatusCode.OK, connectResp.StatusCode);

        // Alice adds 3 polls: normal, simulate-error, simulate-expired
        var okPollResp = await alice.PostAsJsonAsync("/api/polls", new
        {
            pollUrl = "https://lettucemeet.com/l/int-test-ok-1",
            respectWorkingHours = true
        });
        Assert.Equal(HttpStatusCode.Created, okPollResp.StatusCode);
        var okPoll = await okPollResp.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
        var okPollId = okPoll.GetProperty("id").GetGuid();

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

        // Execute sync jobs directly (Hangfire server is disabled in test host for determinism)
        using (var scope = factory.Services.CreateScope())
        {
            var job = scope.ServiceProvider.GetRequiredService<IPollSyncJob>();
            await job.SyncPollAsync(okPollId);
            await job.SyncPollAsync(errPollId);
            await job.SyncPollAsync(expPollId);
        }

        // Verify Alice sees Synced, Failed, and Archived (when includeArchived=true)
        var alicePolls = await alice.GetFromJsonAsync<List<JsonElement>>("/api/polls?includeArchived=true", JsonOpts);
        Assert.NotNull(alicePolls);
        Assert.Equal("Synced", alicePolls!.First(p => p.GetProperty("id").GetGuid() == okPollId).GetProperty("syncStatus").GetString());
        Assert.Equal("Failed", alicePolls.First(p => p.GetProperty("id").GetGuid() == errPollId).GetProperty("syncStatus").GetString());
        Assert.Equal("Archived", alicePolls.First(p => p.GetProperty("id").GetGuid() == expPollId).GetProperty("syncStatus").GetString());

        // Verify strict multi-user isolation for Bob
        var bobPolls = await bob.GetFromJsonAsync<List<JsonElement>>("/api/polls?includeArchived=true", JsonOpts);
        Assert.NotNull(bobPolls);
        Assert.DoesNotContain(bobPolls!, p => p.GetProperty("id").GetGuid() == okPollId);

        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"/api/polls/{okPollId}/attempts")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.PostAsync($"/api/polls/{okPollId}/sync", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.DeleteAsync($"/api/polls/{okPollId}")).StatusCode);

        // Verify Google Calendar Webhook security + trigger
        string channelId;
        string channelToken;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MeetMeshDbContext>();
            var primaryCal = await db.MonitoredCalendars.FirstAsync(c => c.IsPrimary && c.WebhookChannelId != null);
            channelId = primaryCal.WebhookChannelId!;
            channelToken = primaryCal.WebhookChannelToken!;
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
}
