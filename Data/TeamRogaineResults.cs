namespace PunchDesk.Data;

internal enum TeamRogaineStatus { WaitingForReadouts, MissingStart, MissingFinish, InvalidTime, NoCourse, OverTime, Ok }
internal enum TeamControlStatus { Missing, Counted, IntervalExceeded, MissingTime }

internal sealed record TeamMemberReadout(long Id, DateTimeOffset? Finish, List<CardPunch> Punches);

internal sealed record TeamMemberResult(RogaineTeamMember Member, TeamMemberReadout? Readout,
    ILookup<int, CardPunch> Controls);

internal sealed record TeamControlResult(int Code, int Points, TeamControlStatus Status)
{
    internal bool Counted => Status == TeamControlStatus.Counted;
}

internal sealed record TeamRogaineResult(RogaineTeam Team, DateTimeOffset? Start, DateTimeOffset? Finish, TimeSpan? Elapsed,
    TeamRogaineStatus Status, IReadOnlyList<TeamMemberResult> Members, IReadOnlyList<TeamControlResult> Controls,
    long CollectedPoints, RogaineScore? Score)
{
    internal int ReadoutCount => Members.Count(member => member.Readout is not null);
}

internal static class TeamRogaineResults
{
    internal static DateTimeOffset? ResolveStart(DateOnly date, TimeOnly? time) => time is { } start
        ? new DateTimeOffset(date.ToDateTime(start, DateTimeKind.Local)) : null;

    internal static TeamRogaineResult Calculate(RogaineTeam team, Course? course, RogaineRules rules, DateTimeOffset? start,
        IReadOnlyDictionary<long, TeamMemberReadout> readouts, IReadOnlyDictionary<int, int> pointsByCode)
    {
        var codes = course?.GetControlCodes().Distinct().ToArray() ?? [];
        var allowed = codes.ToHashSet();
        var members = team.Members.Select(member =>
        {
            var readout = readouts.GetValueOrDefault(member.ParticipantId);
            var punches = readout is null ? Enumerable.Empty<CardPunch>() : readout.Punches.Where(punch =>
                allowed.Contains(punch.Code) && !(punch.Time < start || punch.Time > readout.Finish));
            return new TeamMemberResult(member, readout, punches.ToLookup(punch => punch.Code));
        }).ToArray();

        var maxInterval = rules.MaxTeamControlIntervalMinutes is int minutes ? TimeSpan.FromMinutes(minutes) : (TimeSpan?)null;
        var controls = codes.Select(code => new TeamControlResult(code,
            pointsByCode.GetValueOrDefault(code, RogaineRules.DefaultControlPoints),
            CheckControl(code, members, maxInterval))).ToArray();
        var allRead = members.Length > 0 && members.All(member => member.Readout is not null);
        var allFinished = allRead && members.All(member => member.Readout!.Finish.HasValue);
        var finish = allFinished ? members.Max(member => member.Readout!.Finish) : null;
        var elapsed = finish - start;
        var status = (course, start, allRead, allFinished) switch
        {
            (null, _, _, _) => TeamRogaineStatus.NoCourse,
            (_, null, _, _) => TeamRogaineStatus.MissingStart,
            (_, _, false, _) => TeamRogaineStatus.WaitingForReadouts,
            (_, _, _, false) => TeamRogaineStatus.MissingFinish,
            _ when members.Any(member => member.Readout!.Finish <= start) => TeamRogaineStatus.InvalidTime,
            _ when elapsed > ReadoutAssessment.GetTimeCutoff(course, rules) => TeamRogaineStatus.OverTime,
            _ => TeamRogaineStatus.Ok
        };
        var collected = controls.Where(control => control.Counted).Sum(control => (long)control.Points);
        var score = status == TeamRogaineStatus.Ok ? rules.WithCourseLimit(course?.TimeLimitMinutes).Score(elapsed!.Value, collected) : null;
        return new TeamRogaineResult(team, start, finish, status == TeamRogaineStatus.InvalidTime ? null : elapsed,
            status, members, controls, collected, score);
    }

    private static TeamControlStatus CheckControl(int code, IReadOnlyList<TeamMemberResult> members, TimeSpan? maxInterval)
    {
        if (members.Count == 0 || members.Any(member => !member.Controls.Contains(code)))
            return TeamControlStatus.Missing;
        if (maxInterval is null)
            return TeamControlStatus.Counted;

        var times = members.SelectMany(member => member.Controls[code]).Select(punch => punch.Time).ToArray();
        if (times.Length == 1)
            return TeamControlStatus.Counted;
        if (times.Any(time => time is null))
            return TeamControlStatus.MissingTime;
        return times.Max() - times.Min() > maxInterval ? TeamControlStatus.IntervalExceeded : TeamControlStatus.Counted;
    }
}
