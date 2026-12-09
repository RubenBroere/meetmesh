using NodaTime;

namespace MeetMesh.Core.Entities;

public sealed class UserConnection
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public required string GoogleEmail { get; set; }
    public required string EncryptedRefreshToken { get; set; }
    public string? EncryptedAccessToken { get; set; }
    public Instant? AccessTokenExpiresAt { get; set; }
    public Instant ConnectedAt { get; set; }
    public Instant UpdatedAt { get; set; }

    public User User { get; set; } = null!;
    public ICollection<MonitoredCalendar> MonitoredCalendars { get; set; } = [];
}

public sealed class MonitoredCalendar
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserConnectionId { get; set; }
    public required string GoogleCalendarId { get; set; }
    public required string Summary { get; set; }
    public bool IsPrimary { get; set; }
    public bool IsEnabled { get; set; } = true;

    public string? WebhookChannelId { get; set; }
    public string? WebhookResourceId { get; set; }
    public string? WebhookChannelToken { get; set; }
    public Instant? WebhookExpiresAt { get; set; }

    public UserConnection UserConnection { get; set; } = null!;
}
