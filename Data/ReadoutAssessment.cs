namespace PunchDesk.Data;

internal enum ReadoutStatus { Unlinked, NoCourse, Incomplete, InvalidTime, CourseError, Ok, Disqualified }

internal sealed record ReadoutAssessment(TimeSpan? Elapsed, ReadoutStatus Status, IReadOnlyList<PunchComparison> Comparison)
{
    internal RogaineRules? Rogaine { get; init; }

    public static ReadoutAssessment Evaluate(bool linked, Course? course, DateTimeOffset? start,
        DateTimeOffset? finish, IReadOnlyList<CardPunch> punches, RogaineRules? rogaine = null)
    {
        var rules = rogaine?.WithCourseLimit(course?.TimeLimitMinutes);
        var comparison = rules is not null ? CourseCheck.CompareUnordered(course, punches) : CourseCheck.Compare(course, punches);
        var elapsed = finish - start;
        var status = (linked, course, elapsed) switch
        {
            (false, _, _) => ReadoutStatus.Unlinked,
            (_, null, _) => ReadoutStatus.NoCourse,
            (_, _, null) => ReadoutStatus.Incomplete,
            _ when elapsed <= TimeSpan.Zero => ReadoutStatus.InvalidTime,
            _ when elapsed > GetTimeCutoff(course, rogaine) => ReadoutStatus.Disqualified,
            _ when comparison.Any(row => row.Match is PunchMatch.Missing or PunchMatch.OutOfOrder) => ReadoutStatus.CourseError,
            _ => ReadoutStatus.Ok
        };
        return new ReadoutAssessment(elapsed, status, comparison) { Rogaine = rules };
    }

    internal static TimeSpan? GetTimeCutoff(Course? course, RogaineRules? rogaine)
    {
        if (course is null)
            return null;
        if (rogaine is null)
            return course.TimeLimitMinutes is int limit ? TimeSpan.FromMinutes(limit) : null;
        return rogaine.MaxOvertimeMinutes is int maximum
            ? TimeSpan.FromMinutes((course.TimeLimitMinutes ?? rogaine.LimitMinutes) + maximum) : null;
    }
}
