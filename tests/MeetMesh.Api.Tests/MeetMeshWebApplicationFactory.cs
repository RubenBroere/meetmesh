using System.Security.Claims;
using System.Text.Encodings.Web;
using MeetMesh.Core.Availability;
using MeetMesh.Core.Entities;
using MeetMesh.SyncWorker.Connectors;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NodaTime;
using Testcontainers.PostgreSql;
using Xunit;

namespace MeetMesh.Api.Tests;

public sealed class MeetMeshWebApplicationFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("meetmesh_test")
        .WithUsername("meetmesh")
        .WithPassword("meetmesh")
        .Build();

    public string ConnectionString => _postgres.GetConnectionString();

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
    }

    public new async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        builder.UseSetting("ConnectionStrings:DefaultConnection", ConnectionString);
        builder.UseSetting("MeetMesh:EnableHangfireServer", "false");
        builder.UseSetting("MeetMesh:AllowPrivateFailureWebhooks", "true");
        builder.UseSetting("MeetMesh:AllowPrivateCalendarFeeds", "true");
        builder.UseSetting("MeetMesh:PublicBaseUrl", "http://localhost:8080");
        builder.UseSetting("Keycloak:Authority", "http://localhost:8081/realms/meetmesh");
        builder.UseSetting("Keycloak:ClientId", "meetmesh-api");
        builder.UseSetting("Keycloak:ClientSecret", "meetmesh-dev-secret");
        builder.UseSetting("Keycloak:AdminRole", "meetmesh-admin");
        builder.UseSetting("Keycloak:RequireHttpsMetadata", "false");

        builder.ConfigureServices(services =>
        {
            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                options.DefaultForbidScheme = TestAuthHandler.SchemeName;
            }).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });

            services.RemoveAll<IPollConnector>();
            services.AddScoped<IPollConnector>(sp => new TestPollConnector(
                PollProvider.LettuceMeet,
                sp.GetRequiredService<IAvailabilityEngine>(),
                sp.GetRequiredService<IClock>()));
            services.AddScoped<IPollConnector>(sp => new TestPollConnector(
                PollProvider.Datumprikker,
                sp.GetRequiredService<IAvailabilityEngine>(),
                sp.GetRequiredService<IClock>()));
            services.AddScoped<IPollConnector>(sp => new TestPollConnector(
                PollProvider.Timeful,
                sp.GetRequiredService<IAvailabilityEngine>(),
                sp.GetRequiredService<IClock>()));
        });
    }

    public HttpClient CreateAuthenticatedClient(string userKey)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, userKey);
        return client;
    }
}

public sealed class TestAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "TestAuth";
    public const string UserHeader = "X-Test-User";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(UserHeader, out var values) || string.IsNullOrWhiteSpace(values.FirstOrDefault()))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var userKey = values.First()!.ToLowerInvariant();
        var claims = new List<Claim>();

        if (userKey == "alice")
        {
            claims.Add(new Claim("sub", "kc-sub-alice"));
            claims.Add(new Claim("email", "alice@meetmesh.local"));
            claims.Add(new Claim("name", "Alice Admin"));
            claims.Add(new Claim(ClaimTypes.Role, "meetmesh-admin"));
            claims.Add(new Claim(ClaimTypes.Role, "meetmesh-user"));
        }
        else if (userKey == "bob")
        {
            claims.Add(new Claim("sub", "kc-sub-bob"));
            claims.Add(new Claim("email", "bob@meetmesh.local"));
            claims.Add(new Claim("name", "Bob Host"));
            claims.Add(new Claim(ClaimTypes.Role, "meetmesh-user"));
        }
        else
        {
            claims.Add(new Claim("sub", $"kc-sub-{userKey}"));
            claims.Add(new Claim("email", $"{userKey}@meetmesh.local"));
            claims.Add(new Claim("name", userKey));
        }

        var identity = new ClaimsIdentity(claims, SchemeName);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, SchemeName);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}

file sealed class TestPollConnector(
    PollProvider provider,
    IAvailabilityEngine availabilityEngine,
    IClock clock) : IPollConnector
{
    public PollProvider Provider => provider;

    public async Task<PollSyncResult> SyncAsync(PollSyncContext context, CancellationToken ct = default)
    {
        var url = context.Poll.PollUrl;
        if (url.Contains("simulate-error", StringComparison.OrdinalIgnoreCase))
        {
            return PollSyncResult.Failure(
                Provider == PollProvider.Datumprikker
                    ? PollSyncErrorCode.SelectorMismatch
                    : PollSyncErrorCode.SchemaChanged,
                "Simulated failure for integration test.",
                transient: false);
        }

        var now = clock.GetCurrentInstant();
        if (url.Contains("simulate-expired", StringComparison.OrdinalIgnoreCase))
        {
            return PollSyncResult.Archived(
                title: $"{Provider} Poll ({context.Poll.ExternalPollId})",
                latestEnd: now - Duration.FromDays(1),
                reason: "All candidate dates are in the past.");
        }

        var tomorrow = now.InUtc().Date.PlusDays(1);
        var candidates = Enumerable.Range(9, 4)
            .Select(hour =>
            {
                var start = tomorrow.At(new LocalTime(hour, 0)).InUtc().ToInstant();
                return new Interval(start, start + Duration.FromHours(1));
            })
            .ToList();

        var window = new Interval(
            candidates.First().Start - Duration.FromHours(1),
            candidates.Last().End + Duration.FromHours(1));
        var busyIntervals = await context.FetchBusyIntervalsAsync(window, ct);

        var evaluations = availabilityEngine.EvaluateCandidateSlots(
            candidates,
            busyIntervals,
            context.Settings,
            context.Poll.RespectWorkingHours);

        var available = evaluations.Count(e => e.Status == SlotEvaluationStatus.Available);
        var maybe = Provider is PollProvider.Datumprikker or PollProvider.Timeful && context.Poll.MarkBufferOverlapAsMaybe
            ? evaluations.Count(e => e.Status == SlotEvaluationStatus.BufferConflict)
            : 0;

        return PollSyncResult.Success(
            evaluated: evaluations.Count,
            available: available,
            maybe: maybe,
            title: context.Poll.Title ?? $"{Provider} Poll ({context.Poll.ExternalPollId})",
            responseId: context.Poll.ExternalResponseId ?? $"test-resp-{context.Poll.ExternalPollId}",
            latestEnd: candidates.Last().End);
    }
}
