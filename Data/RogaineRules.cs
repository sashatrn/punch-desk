namespace PunchDesk.Data;

internal sealed record RogaineRules(int LimitMinutes = 60, int PenaltyPerMinute = 1, int? MaxOvertimeMinutes = 10)
{
    internal const int MaxLimitMinutes = 10080;
    internal const int MaxPoints = 100000;
    internal const int DefaultControlPoints = 1;

    internal RogaineRules WithCourseLimit(int? minutes) => minutes is int limit ? this with { LimitMinutes = limit } : this;

    internal bool ExceedsMaxOvertime(TimeSpan? elapsed) => MaxOvertimeMinutes is int maximum
        && elapsed > TimeSpan.FromMinutes(LimitMinutes + maximum);

    internal RogaineScore Score(TimeSpan elapsed, IReadOnlyList<PunchComparison> comparison,
        IReadOnlyDictionary<int, int>? pointsByCode)
    {
        var collected = comparison.Where(row => row.Match == PunchMatch.Matched)
            .Sum(row => (long)(pointsByCode?.GetValueOrDefault(row.ExpectedCode!.Value, DefaultControlPoints) ?? DefaultControlPoints));
        var overdue = TimeSpan.FromTicks(Math.Max(0, elapsed.Ticks - TimeSpan.FromMinutes(LimitMinutes).Ticks));
        var (lateMinutes, remainder) = Math.DivRem(overdue.Ticks, TimeSpan.TicksPerMinute);
        var penalty = (lateMinutes + (remainder == 0 ? 0 : 1)) * PenaltyPerMinute;
        return new RogaineScore(collected, penalty, Math.Max(0, collected - penalty), overdue);
    }
}

internal sealed record RogaineScore(long Collected, long Penalty, long Net, TimeSpan Overdue);

internal sealed record RogaineSettings(RogaineRules Rules, IReadOnlyDictionary<int, int> PointsByCode);

internal sealed record RogaineCourseSettings(int? LimitMinutes);
