using MeetMesh.Core.Availability;
using MeetMesh.Core.Calendar;
using MeetMesh.Core.Data;
using MeetMesh.Core.Options;
using MeetMesh.Core.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NodaTime;

namespace MeetMesh.Core;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddMeetMeshCore(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<MeetMeshOptions>(configuration.GetSection(MeetMeshOptions.SectionName));
        services.Configure<KeycloakOptions>(configuration.GetSection(KeycloakOptions.SectionName));
        services.Configure<GoogleOAuthOptions>(configuration.GetSection(GoogleOAuthOptions.SectionName));

        var connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection is required.");

        services.AddDbContext<MeetMeshDbContext>(options =>
            options.UseNpgsql(connectionString, npgsql =>
            {
                npgsql.UseNodaTime();
                npgsql.MigrationsAssembly(typeof(MeetMeshDbContext).Assembly.FullName);
            }));

        services.AddDataProtection()
            .SetApplicationName("MeetMesh")
            .PersistKeysToDbContext<MeetMeshDbContext>();

        services.AddSingleton<IClock>(SystemClock.Instance);
        services.AddSingleton<IAvailabilityEngine, AvailabilityEngine>();
        services.AddScoped<ITokenProtector, DataProtectionTokenProtector>();

        var useMock = configuration.GetValue<bool>($"{MeetMeshOptions.SectionName}:UseMockProviders");
        if (useMock)
        {
            services.AddScoped<ICalendarProvider, MockCalendarProvider>();
        }
        else
        {
            services.AddScoped<ICalendarProvider, GoogleCalendarProvider>();
        }

        return services;
    }
}
