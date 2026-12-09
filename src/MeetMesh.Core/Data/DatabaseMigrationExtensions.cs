using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeetMesh.Core.Data;

public static class DatabaseMigrationExtensions
{
    private const long MigrationAdvisoryLockKey = 738291045L;

    public static async Task ApplyMigrationsWithAdvisoryLockAsync(
        this IServiceProvider services,
        CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MeetMeshDbContext>();
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>()
            .CreateLogger("MeetMesh.DatabaseMigration");

        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            logger.LogInformation("Acquiring PostgreSQL advisory lock ({LockKey}) for EF Core migrations...", MigrationAdvisoryLockKey);
            await db.Database.ExecuteSqlRawAsync(
                $"SELECT pg_advisory_lock({MigrationAdvisoryLockKey})",
                cancellationToken);

            var pending = (await db.Database.GetPendingMigrationsAsync(cancellationToken)).ToList();
            if (pending.Count > 0)
            {
                logger.LogInformation("Applying {Count} pending EF Core migration(s): {Migrations}", pending.Count, string.Join(", ", pending));
                await db.Database.MigrateAsync(cancellationToken);
                logger.LogInformation("EF Core migrations applied successfully.");
            }
            else
            {
                logger.LogInformation("Database schema is already up to date.");
            }
        }
        finally
        {
            try
            {
                await db.Database.ExecuteSqlRawAsync(
                    $"SELECT pg_advisory_unlock({MigrationAdvisoryLockKey})",
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to explicitly release advisory lock; it will release automatically when connection closes.");
            }

            await db.Database.CloseConnectionAsync();
        }
    }
}
