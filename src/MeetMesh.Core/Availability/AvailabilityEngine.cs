using MeetMesh.Core.Entities;
using NodaTime;
using NodaTime.Text;

namespace MeetMesh.Core.Availability;

public sealed record CandidateSlotEvaluation(
    Interval Slot,
    SlotEvaluationStatus Status);

public interface IAvailabilityEngine
{
    IReadOnlyList<CandidateSlotEvaluation> EvaluateCandidateSlots(
        IReadOnlyList<Interval> candidates,
        IReadOnlyList<Interval> busyIntervals,
        UserSettings settings,
        bool respectWorkingHours);

    IReadOnlyList<Interval> MergeIntervals(IEnumerable<Interval> intervals);

    IReadOnlyList<Instant> ComputeBookableStartTimes(
        Interval searchRange,
        IReadOnlyList<Interval> busyIntervals,
        UserSettings settings,
        Duration meetingDuration,
        Duration? stepInterval = null,
        int? bufferBeforeOverride = null,
        int? bufferAfterOverride = null);
}

public sealed class AvailabilityEngine : IAvailabilityEngine
{
    private static readonly LocalTimePattern TimePattern = LocalTimePattern.CreateWithInvariantCulture("HH:mm");

    public IReadOnlyList<CandidateSlotEvaluation> EvaluateCandidateSlots(
        IReadOnlyList<Interval> candidates,
        IReadOnlyList<Interval> busyIntervals,
        UserSettings settings,
        bool respectWorkingHours)
    {
        if (candidates.Count == 0)
        {
            return [];
        }

        var mergedRawBusy = MergeIntervals(busyIntervals);
        var bufferBefore = Duration.FromMinutes(Math.Max(0, settings.BufferBeforeMinutes));
        var bufferAfter = Duration.FromMinutes(Math.Max(0, settings.BufferAfterMinutes));

        var expandedBusy = MergeIntervals(
            mergedRawBusy.Select(b => new Interval(b.Start - bufferBefore, b.End + bufferAfter)));

        var timeZone = ResolveTimeZone(settings.TimeZoneId);
        var windowsByDay = BuildWindowLookup(settings.WeeklyWindows);

        var results = new List<CandidateSlotEvaluation>(candidates.Count);
        foreach (var candidate in candidates)
        {
            if (candidate.Duration <= Duration.Zero)
            {
                results.Add(new CandidateSlotEvaluation(candidate, SlotEvaluationStatus.BusyConflict));
                continue;
            }

            if (OverlapsAny(candidate, mergedRawBusy))
            {
                results.Add(new CandidateSlotEvaluation(candidate, SlotEvaluationStatus.BusyConflict));
                continue;
            }

            if (OverlapsAny(candidate, expandedBusy))
            {
                results.Add(new CandidateSlotEvaluation(candidate, SlotEvaluationStatus.BufferConflict));
                continue;
            }

            if (respectWorkingHours && !IsWithinWorkingHours(candidate, timeZone, windowsByDay))
            {
                results.Add(new CandidateSlotEvaluation(candidate, SlotEvaluationStatus.OutsideWorkingHours));
                continue;
            }

            results.Add(new CandidateSlotEvaluation(candidate, SlotEvaluationStatus.Available));
        }

        return results;
    }

    public IReadOnlyList<Interval> MergeIntervals(IEnumerable<Interval> intervals)
    {
        var sorted = intervals
            .Where(i => i.HasStart && i.HasEnd && i.End > i.Start)
            .OrderBy(i => i.Start)
            .ThenBy(i => i.End)
            .ToList();

        if (sorted.Count == 0)
        {
            return [];
        }

        var merged = new List<Interval>(sorted.Count) { sorted[0] };
        for (var i = 1; i < sorted.Count; i++)
        {
            var current = sorted[i];
            var last = merged[^1];

            if (current.Start <= last.End)
            {
                var newEnd = current.End > last.End ? current.End : last.End;
                merged[^1] = new Interval(last.Start, newEnd);
            }
            else
            {
                merged.Add(current);
            }
        }

        return merged;
    }

    public IReadOnlyList<Instant> ComputeBookableStartTimes(
        Interval searchRange,
        IReadOnlyList<Interval> busyIntervals,
        UserSettings settings,
        Duration meetingDuration,
        Duration? stepInterval = null,
        int? bufferBeforeOverride = null,
        int? bufferAfterOverride = null)
    {
        if (meetingDuration <= Duration.Zero || searchRange.Duration < meetingDuration)
        {
            return [];
        }

        var step = stepInterval ?? Duration.FromMinutes(15);
        if (step <= Duration.Zero)
        {
            step = meetingDuration;
        }

        var timeZone = ResolveTimeZone(settings.TimeZoneId);
        var windowsByDay = BuildWindowLookup(settings.WeeklyWindows);

        var bufferBefore = Duration.FromMinutes(Math.Max(0, bufferBeforeOverride ?? settings.BufferBeforeMinutes));
        var bufferAfter = Duration.FromMinutes(Math.Max(0, bufferAfterOverride ?? settings.BufferAfterMinutes));

        var expandedBusy = MergeIntervals(
            MergeIntervals(busyIntervals).Select(b => new Interval(b.Start - bufferBefore, b.End + bufferAfter)));

        var workingIntervals = BuildWorkingIntervalsInRange(searchRange, timeZone, windowsByDay);
        var openIntervals = SubtractIntervals(workingIntervals, expandedBusy);

        var starts = new List<Instant>();
        foreach (var open in openIntervals)
        {
            var cursor = open.Start;
            while (cursor + meetingDuration <= open.End)
            {
                starts.Add(cursor);
                cursor += step;
            }
        }

        return starts;
    }

    private static DateTimeZone ResolveTimeZone(string timeZoneId)
    {
        return DateTimeZoneProviders.Tzdb.GetZoneOrNull(timeZoneId) ?? DateTimeZone.Utc;
    }

    private static Dictionary<IsoDayOfWeek, (LocalTime Start, LocalTime End)> BuildWindowLookup(
        IEnumerable<DailyWorkingWindow> windows)
    {
        var lookup = new Dictionary<IsoDayOfWeek, (LocalTime, LocalTime)>();
        foreach (var w in windows)
        {
            if (!w.Enabled)
            {
                continue;
            }

            var startResult = TimePattern.Parse(w.StartTime);
            var endResult = TimePattern.Parse(w.EndTime);
            if (startResult.Success && endResult.Success && endResult.Value > startResult.Value)
            {
                lookup[w.DayOfWeek] = (startResult.Value, endResult.Value);
            }
        }

        return lookup;
    }

    private static bool OverlapsAny(Interval candidate, IReadOnlyList<Interval> sortedDisjointBusy)
    {
        foreach (var busy in sortedDisjointBusy)
        {
            if (busy.Start >= candidate.End)
            {
                break;
            }

            if (candidate.Start < busy.End && busy.Start < candidate.End)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsWithinWorkingHours(
        Interval candidate,
        DateTimeZone timeZone,
        Dictionary<IsoDayOfWeek, (LocalTime Start, LocalTime End)> windowsByDay)
    {
        var zonedStart = candidate.Start.InZone(timeZone);
        // Subtract 1 tick from end so a slot ending exactly at 17:00 or 00:00 stays on the same local day
        var zonedEndInclusive = (candidate.End - Duration.FromNanoseconds(1)).InZone(timeZone);

        if (zonedStart.Date != zonedEndInclusive.Date)
        {
            return false;
        }

        if (!windowsByDay.TryGetValue(zonedStart.DayOfWeek, out var window))
        {
            return false;
        }

        var dayWindowStart = timeZone.AtLeniently(zonedStart.Date + window.Start).ToInstant();
        var dayWindowEnd = timeZone.AtLeniently(zonedStart.Date + window.End).ToInstant();

        return candidate.Start >= dayWindowStart && candidate.End <= dayWindowEnd;
    }

    private static IReadOnlyList<Interval> BuildWorkingIntervalsInRange(
        Interval searchRange,
        DateTimeZone timeZone,
        Dictionary<IsoDayOfWeek, (LocalTime Start, LocalTime End)> windowsByDay)
    {
        var startDate = searchRange.Start.InZone(timeZone).Date;
        var endDate = searchRange.End.InZone(timeZone).Date;
        var intervals = new List<Interval>();

        for (var date = startDate; date <= endDate; date = date.PlusDays(1))
        {
            if (!windowsByDay.TryGetValue(date.DayOfWeek, out var window))
            {
                continue;
            }

            var winStart = timeZone.AtLeniently(date + window.Start).ToInstant();
            var winEnd = timeZone.AtLeniently(date + window.End).ToInstant();

            var clampedStart = winStart < searchRange.Start ? searchRange.Start : winStart;
            var clampedEnd = winEnd > searchRange.End ? searchRange.End : winEnd;

            if (clampedEnd > clampedStart)
            {
                intervals.Add(new Interval(clampedStart, clampedEnd));
            }
        }

        return intervals;
    }

    private static IReadOnlyList<Interval> SubtractIntervals(
        IReadOnlyList<Interval> openRanges,
        IReadOnlyList<Interval> sortedBusy)
    {
        var result = new List<Interval>();

        foreach (var open in openRanges)
        {
            var cursor = open.Start;
            foreach (var busy in sortedBusy)
            {
                if (busy.End <= cursor)
                {
                    continue;
                }

                if (busy.Start >= open.End)
                {
                    break;
                }

                if (busy.Start > cursor)
                {
                    result.Add(new Interval(cursor, busy.Start));
                }

                cursor = busy.End > cursor ? busy.End : cursor;
                if (cursor >= open.End)
                {
                    break;
                }
            }

            if (cursor < open.End)
            {
                result.Add(new Interval(cursor, open.End));
            }
        }

        return result;
    }
}
