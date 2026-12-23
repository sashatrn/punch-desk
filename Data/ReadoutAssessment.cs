namespace PunchDesk.Data;

internal enum ReadoutStatus { Unlinked, NoCourse, Incomplete, InvalidTime, CourseError, Ok }

internal sealed record ReadoutAssessment(TimeSpan? Elapsed, ReadoutStatus Status, IReadOnlyList<PunchComparison> Comparison)
{
    public static ReadoutAssessment Evaluate(bool linked, Course? course, DateTimeOffset? start,
        DateTimeOffset? finish, IReadOnlyList<CardPunch> punches, bool freeOrder = false)
    {
        var comparison = freeOrder ? CourseCheck.CompareUnordered(course, punches) : CourseCheck.Compare(course, punches);
        var elapsed = finish - start;
        var status = (linked, course, elapsed) switch
        {
            (false, _, _) => ReadoutStatus.Unlinked,
            (_, null, _) => ReadoutStatus.NoCourse,
            (_, _, null) => ReadoutStatus.Incomplete,
            _ when elapsed <= TimeSpan.Zero => ReadoutStatus.InvalidTime,
            _ when comparison.Any(row => row.Match is PunchMatch.Missing or PunchMatch.OutOfOrder) => ReadoutStatus.CourseError,
            _ => ReadoutStatus.Ok
        };
        return new ReadoutAssessment(elapsed, status, comparison);
    }
}
