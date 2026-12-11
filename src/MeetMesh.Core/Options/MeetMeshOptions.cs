namespace MeetMesh.Core.Options;

public sealed class MeetMeshOptions
{
    public const string SectionName = "MeetMesh";

    public string PublicBaseUrl { get; set; } = "http://localhost:8080";
    public int MaxConcurrentBrowserJobs { get; set; } = 2;
    public int PeriodicSyncIntervalMinutes { get; set; } = 30;
    public bool AllowPrivateFailureWebhooks { get; set; } = false;
    public bool AllowPrivateCalendarFeeds { get; set; } = false;
}

public sealed class KeycloakOptions
{
    public const string SectionName = "Keycloak";

    public string Authority { get; set; } = "http://localhost:8081/realms/meetmesh";
    public string? MetadataAddress { get; set; }
    public string ClientId { get; set; } = "meetmesh-api";
    public string ClientSecret { get; set; } = "meetmesh-dev-secret";
    public string AdminRole { get; set; } = "meetmesh-admin";
    public bool RequireHttpsMetadata { get; set; } = true;
}

public sealed class GoogleOAuthOptions
{
    public const string SectionName = "Google";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
}
