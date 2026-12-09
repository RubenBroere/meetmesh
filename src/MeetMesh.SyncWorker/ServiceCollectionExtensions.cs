using Hangfire;
using Hangfire.PostgreSql;
using MeetMesh.Core.Availability;
using MeetMesh.Core.Entities;
using MeetMesh.Core.Options;
using MeetMesh.SyncWorker.Connectors;
using MeetMesh.SyncWorker.Jobs;
using MeetMesh.SyncWorker.Notifications;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NodaTime;

namespace MeetMesh.SyncWorker;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddMeetMeshSyncWorker(
        this IServiceCollection services,
        IConfiguration configuration,
        bool enableHangfireServer = true)
    {
        var connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection is required.");

        services.AddHangfire(config => config
            .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
            .UseSimpleAssemblyNameTypeSerializer()
            .UseRecommendedSerializerSettings()
            .UsePostgreSqlStorage(opts => opts.UseNpgsqlConnection(connectionString), new PostgreSqlStorageOptions
            {
                SchemaName = "hangfire",
                PrepareSchemaIfNecessary = true
            }));

        if (enableHangfireServer)
        {
            services.AddHangfireServer(options =>
            {
                options.WorkerCount = Math.Clamp(Environment.ProcessorCount, 2, 4);
                options.Queues = ["default"];
            });
        }

        services.AddSingleton<ProviderRateLimiterRegistry>();
        services.AddSingleton<IPlaywrightBrowserPool, PlaywrightBrowserPool>();

        services.AddHttpClient<IFailureWebhookNotifier, FailureWebhookNotifier>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
        });

        var useMock = configuration.GetValue<bool>($"{MeetMeshOptions.SectionName}:UseMockProviders");
        if (useMock)
        {
            services.AddScoped<IPollConnector>(sp => new MockPollConnector(
                PollProvider.LettuceMeet,
                sp.GetRequiredService<IAvailabilityEngine>(),
                sp.GetRequiredService<IClock>()));
            services.AddScoped<IPollConnector>(sp => new MockPollConnector(
                PollProvider.Datumprikker,
                sp.GetRequiredService<IAvailabilityEngine>(),
                sp.GetRequiredService<IClock>()));
        }
        else
        {
            services.AddHttpClient<LettuceMeetConnector>(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(20);
            });
            services.AddScoped<IPollConnector>(sp => sp.GetRequiredService<LettuceMeetConnector>());
            services.AddScoped<IPollConnector, DatumprikkerConnector>();
        }

        services.AddScoped<IPollSyncJob, PollSyncJob>();
        services.AddScoped<WebhookRenewalJob>();
        services.AddScoped<PeriodicPollSyncJob>();

        return services;
    }

    public static void RegisterMeetMeshRecurringJobs(
        this IServiceProvider services,
        IConfiguration configuration)
    {
        var recurringJobs = services.GetRequiredService<IRecurringJobManager>();
        var intervalMinutes = Math.Clamp(
            configuration.GetValue<int?>($"{MeetMeshOptions.SectionName}:PeriodicSyncIntervalMinutes") ?? 30,
            5,
            360);

        recurringJobs.AddOrUpdate<WebhookRenewalJob>(
            WebhookRenewalJob.JobId,
            job => job.RenewExpiringWatchesAsync(CancellationToken.None),
            "0 */12 * * *");

        recurringJobs.AddOrUpdate<PeriodicPollSyncJob>(
            PeriodicPollSyncJob.JobId,
            job => job.EnqueueActivePollsAsync(CancellationToken.None),
            $"*/{intervalMinutes} * * * *");
    }
}
