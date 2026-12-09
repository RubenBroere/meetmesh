using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace MeetMesh.Core.Data;

public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<MeetMeshDbContext>
{
    public MeetMeshDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
            ?? "Host=localhost;Port=5432;Database=meetmesh;Username=meetmesh;Password=meetmesh";

        var builder = new DbContextOptionsBuilder<MeetMeshDbContext>();
        builder.UseNpgsql(connectionString, npgsql => npgsql.UseNodaTime());

        return new MeetMeshDbContext(builder.Options);
    }
}
