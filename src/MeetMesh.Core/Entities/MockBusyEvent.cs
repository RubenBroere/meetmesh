using NodaTime;

namespace MeetMesh.Core.Entities;

public sealed class MockBusyEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public string CalendarId { get; set; } = "primary";
    public required string Title { get; set; }
    public Interval TimeSlot { get; set; }
    public Instant CreatedAt { get; set; }

    public User User { get; set; } = null!;
}
