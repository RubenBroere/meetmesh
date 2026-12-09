using NodaTime;

namespace MeetMesh.Core.Entities;

public sealed class UserSettings
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public string TimeZoneId { get; set; } = "UTC";
    public int BufferBeforeMinutes { get; set; } = 15;
    public int BufferAfterMinutes { get; set; } = 15;
    public List<DailyWorkingWindow> WeeklyWindows { get; set; } = CreateDefaultWindows();
    public string? FailureWebhookUrl { get; set; }
    public Instant UpdatedAt { get; set; }

    public User User { get; set; } = null!;

    public static List<DailyWorkingWindow> CreateDefaultWindows() =>
    [
        new() { DayOfWeek = IsoDayOfWeek.Monday, Enabled = true, StartTime = "09:00", EndTime = "17:00" },
        new() { DayOfWeek = IsoDayOfWeek.Tuesday, Enabled = true, StartTime = "09:00", EndTime = "17:00" },
        new() { DayOfWeek = IsoDayOfWeek.Wednesday, Enabled = true, StartTime = "09:00", EndTime = "17:00" },
        new() { DayOfWeek = IsoDayOfWeek.Thursday, Enabled = true, StartTime = "09:00", EndTime = "17:00" },
        new() { DayOfWeek = IsoDayOfWeek.Friday, Enabled = true, StartTime = "09:00", EndTime = "17:00" },
        new() { DayOfWeek = IsoDayOfWeek.Saturday, Enabled = false, StartTime = "10:00", EndTime = "14:00" },
        new() { DayOfWeek = IsoDayOfWeek.Sunday, Enabled = false, StartTime = "10:00", EndTime = "14:00" },
    ];
}

public sealed class DailyWorkingWindow
{
    public IsoDayOfWeek DayOfWeek { get; set; }
    public bool Enabled { get; set; }
    public string StartTime { get; set; } = "09:00";
    public string EndTime { get; set; } = "17:00";
}
