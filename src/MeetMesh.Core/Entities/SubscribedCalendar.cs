using NodaTime;

namespace MeetMesh.Core.Entities;

public sealed class SubscribedCalendar
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public required string Name { get; set; }
    public required string FeedUrl { get; set; }
    public bool IsEnabled { get; set; } = true;
    public string? ETag { get; set; }
    public string? LastModifiedHeader { get; set; }
    public Instant? LastSyncedAt { get; set; }
    public int LastEventCount { get; set; }
    public string? LastError { get; set; }
    public Instant CreatedAt { get; set; }
    public Instant UpdatedAt { get; set; }

    public User User { get; set; } = null!;
}
