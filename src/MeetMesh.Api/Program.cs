using System.Text.Json.Serialization;
using Hangfire;
using MeetMesh.Api.Auth;
using MeetMesh.Api.Endpoints;
using MeetMesh.Core;
using MeetMesh.Core.Data;
using MeetMesh.Core.Options;
using MeetMesh.SyncWorker;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using NodaTime;
using NodaTime.Serialization.SystemTextJson;

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.ConfigureForNodaTime(DateTimeZoneProviders.Tzdb);
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor
        | ForwardedHeaders.XForwardedProto
        | ForwardedHeaders.XForwardedHost;
    // Trust container reverse proxies (Traefik, Caddy, Railway, Fly.io, Nginx)
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

builder.Services.AddMeetMeshCore(builder.Configuration);

var enableHangfireServer = builder.Configuration.GetValue<bool?>("MeetMesh:EnableHangfireServer") ?? true;
builder.Services.AddMeetMeshSyncWorker(builder.Configuration, enableHangfireServer);

builder.Services.AddMeetMeshKeycloakAuth(builder.Configuration);

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection is required.");

builder.Services.AddHealthChecks()
    .AddNpgSql(connectionString, name: "postgresql");

var app = builder.Build();

app.UseForwardedHeaders();

// Auto-apply EF Core migrations on startup guarded by a PostgreSQL advisory lock
await app.Services.ApplyMigrationsWithAdvisoryLockAsync();

if (enableHangfireServer)
{
    app.Services.RegisterMeetMeshRecurringJobs(app.Configuration);
}

app.UseDefaultFiles();
app.UseStaticFiles();

app.UseAuthentication();
app.UseAuthorization();

var keycloakOpts = app.Services.GetRequiredService<IOptions<KeycloakOptions>>();
app.UseHangfireDashboard("/hangfire", new DashboardOptions
{
    Authorization = [new HangfireAdminAuthorizationFilter(keycloakOpts)],
    DashboardTitle = "MeetMesh Sync Queue"
});

app.MapHealthChecks("/health").AllowAnonymous();
app.MapAuthEndpoints();
app.MapCalendarEndpoints();
app.MapWebhookEndpoints();
app.MapPollEndpoints();
app.MapSettingsEndpoints();

app.MapFallbackToFile("index.html");

app.Run();

public partial class Program;
