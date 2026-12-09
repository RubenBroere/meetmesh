using MeetMesh.Core.Availability;
using MeetMesh.Core.Entities;
using NodaTime;
using Xunit;

namespace MeetMesh.Core.Tests;

public sealed class AvailabilityEngineTests
{
    private readonly AvailabilityEngine _engine = new();

    private static UserSettings CreateSettings(
        string timeZone = "UTC",
        int bufferBefore = 15,
        int bufferAfter = 15) => new()
        {
            UserId = Guid.NewGuid(),
            TimeZoneId = timeZone,
            BufferBeforeMinutes = bufferBefore,
            BufferAfterMinutes = bufferAfter,
            WeeklyWindows = UserSettings.CreateDefaultWindows()
        };

    [Fact]
    public void EvaluateCandidateSlots_DistinguishesAvailable_BufferConflict_BusyConflict_AndOutsideWorkingHours()
    {
        // Monday 2026-12-14
        var monday = new LocalDate(2026, 12, 14);
        var busy = new[]
        {
            new Interval(
                monday.At(new LocalTime(10, 0)).InUtc().ToInstant(),
                monday.At(new LocalTime(11, 0)).InUtc().ToInstant())
        };

        var candidates = new[]
        {
            // 09:00-09:30 -> clear (ends 30m before busy, bufferBefore is 15m)
            new Interval(monday.At(new LocalTime(9, 0)).InUtc().ToInstant(), monday.At(new LocalTime(9, 30)).InUtc().ToInstant()),
            // 09:30-10:00 -> overlaps 15m buffer before 10:00
            new Interval(monday.At(new LocalTime(9, 30)).InUtc().ToInstant(), monday.At(new LocalTime(10, 0)).InUtc().ToInstant()),
            // 10:30-11:00 -> directly overlaps busy
            new Interval(monday.At(new LocalTime(10, 30)).InUtc().ToInstant(), monday.At(new LocalTime(11, 0)).InUtc().ToInstant()),
            // 11:00-11:30 -> overlaps 15m buffer after 11:00
            new Interval(monday.At(new LocalTime(11, 0)).InUtc().ToInstant(), monday.At(new LocalTime(11, 30)).InUtc().ToInstant()),
            // 11:15-11:45 -> clear (starts exactly at busy.End + 15m buffer)
            new Interval(monday.At(new LocalTime(11, 15)).InUtc().ToInstant(), monday.At(new LocalTime(11, 45)).InUtc().ToInstant()),
            // 19:00-20:00 -> outside Mon 09:00-17:00 working hours
            new Interval(monday.At(new LocalTime(19, 0)).InUtc().ToInstant(), monday.At(new LocalTime(20, 0)).InUtc().ToInstant())
        };

        var settings = CreateSettings("UTC", bufferBefore: 15, bufferAfter: 15);
        var results = _engine.EvaluateCandidateSlots(candidates, busy, settings, respectWorkingHours: true);

        Assert.Equal(SlotEvaluationStatus.Available, results[0].Status);
        Assert.Equal(SlotEvaluationStatus.BufferConflict, results[1].Status);
        Assert.Equal(SlotEvaluationStatus.BusyConflict, results[2].Status);
        Assert.Equal(SlotEvaluationStatus.BufferConflict, results[3].Status);
        Assert.Equal(SlotEvaluationStatus.Available, results[4].Status);
        Assert.Equal(SlotEvaluationStatus.OutsideWorkingHours, results[5].Status);
    }

    [Fact]
    public void EvaluateCandidateSlots_RespectWorkingHoursFalse_AllowsEveningAndWeekendSlots()
    {
        // Saturday 2026-12-19 19:00-21:00 UTC (normally disabled in weekly windows)
        var saturday = new LocalDate(2026, 12, 19);
        var dinnerSlot = new Interval(
            saturday.At(new LocalTime(19, 0)).InUtc().ToInstant(),
            saturday.At(new LocalTime(21, 0)).InUtc().ToInstant());

        var settings = CreateSettings("UTC");

        var strict = _engine.EvaluateCandidateSlots([dinnerSlot], [], settings, respectWorkingHours: true);
        var social = _engine.EvaluateCandidateSlots([dinnerSlot], [], settings, respectWorkingHours: false);

        Assert.Equal(SlotEvaluationStatus.OutsideWorkingHours, strict[0].Status);
        Assert.Equal(SlotEvaluationStatus.Available, social[0].Status);
    }

    [Fact]
    public void EvaluateCandidateSlots_RespectsTimeZoneAndDstOffset()
    {
        // Europe/Amsterdam in summer (CEST = UTC+2): 09:00-17:00 local == 07:00-15:00 UTC
        var summerMonday = new LocalDate(2026, 7, 6);
        var settings = CreateSettings("Europe/Amsterdam", 0, 0);

        var candidates = new[]
        {
            // 07:00-08:00 UTC = 09:00-10:00 CEST (within working hours)
            new Interval(summerMonday.At(new LocalTime(7, 0)).InUtc().ToInstant(), summerMonday.At(new LocalTime(8, 0)).InUtc().ToInstant()),
            // 15:00-16:00 UTC = 17:00-18:00 CEST (outside working hours)
            new Interval(summerMonday.At(new LocalTime(15, 0)).InUtc().ToInstant(), summerMonday.At(new LocalTime(16, 0)).InUtc().ToInstant())
        };

        var results = _engine.EvaluateCandidateSlots(candidates, [], settings, respectWorkingHours: true);
        Assert.Equal(SlotEvaluationStatus.Available, results[0].Status);
        Assert.Equal(SlotEvaluationStatus.OutsideWorkingHours, results[1].Status);
    }

    [Fact]
    public void ComputeBookableStartTimes_SubtractsExpandedBusyAndSlicesDuration()
    {
        var monday = new LocalDate(2026, 12, 14);
        var settings = CreateSettings("UTC", bufferBefore: 15, bufferAfter: 15);
        settings.WeeklyWindows =
        [
            new DailyWorkingWindow { DayOfWeek = IsoDayOfWeek.Monday, Enabled = true, StartTime = "09:00", EndTime = "12:00" }
        ];

        // Busy 10:00–11:00 -> with 15m buffers blocks 09:45–11:15
        // Open windows left: 09:00–09:45 (45m) and 11:15–12:00 (45m)
        var busy = new[]
        {
            new Interval(monday.At(new LocalTime(10, 0)).InUtc().ToInstant(), monday.At(new LocalTime(11, 0)).InUtc().ToInstant())
        };

        var range = new Interval(
            monday.At(new LocalTime(0, 0)).InUtc().ToInstant(),
            monday.PlusDays(1).At(new LocalTime(0, 0)).InUtc().ToInstant());

        var starts = _engine.ComputeBookableStartTimes(
            range,
            busy,
            settings,
            meetingDuration: Duration.FromMinutes(30),
            stepInterval: Duration.FromMinutes(15));

        // 09:00, 09:15 (from 09:00–09:45) and 11:15, 11:30 (from 11:15–12:00)
        Assert.Equal(4, starts.Count);
        Assert.Equal(monday.At(new LocalTime(9, 0)).InUtc().ToInstant(), starts[0]);
        Assert.Equal(monday.At(new LocalTime(9, 15)).InUtc().ToInstant(), starts[1]);
        Assert.Equal(monday.At(new LocalTime(11, 15)).InUtc().ToInstant(), starts[2]);
        Assert.Equal(monday.At(new LocalTime(11, 30)).InUtc().ToInstant(), starts[3]);
    }
}
