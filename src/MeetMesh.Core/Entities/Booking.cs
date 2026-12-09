using NodaTime;

namespace MeetMesh.Core.Entities;

public sealed class BookingLink
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public required string Slug { get; set; }
    public required string Title { get; set; }
    public int[] AllowedDurations { get; set; } = [15, 30, 60];
    public int BufferBeforeMinutes { get; set; } = 15;
    public int BufferAfterMinutes { get; set; } = 15;
    public Instant? ExpiresAt { get; set; }
    public int? MaxUses { get; set; }
    public int CurrentUses { get; set; }
    public bool IsActive { get; set; } = true;
    public Instant CreatedAt { get; set; }

    public User User { get; set; } = null!;
    public ICollection<Booking> Bookings { get; set; } = [];
}

public sealed class Booking
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public Guid BookingLinkId { get; set; }
    public required string GuestName { get; set; }
    public required string GuestEmail { get; set; }
    public int DurationMinutes { get; set; }
    public Interval TimeSlot { get; set; }
    public BookingStatus Status { get; set; } = BookingStatus.Confirmed;
    public string? GoogleEventId { get; set; }
    public Instant CreatedAt { get; set; }

    public User User { get; set; } = null!;
    public BookingLink BookingLink { get; set; } = null!;
}
