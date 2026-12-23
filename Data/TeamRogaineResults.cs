namespace PunchDesk.Data;

internal enum TeamRogaineStatus { WaitingForReadouts, MissingStart, MissingFinish, InvalidTime, NoCourse, OverTime, Ok }

internal sealed record TeamMemberReadout(long Id, DateTimeOffset? Finish, List<CardPunch> Punches);

internal sealed record TeamMemberResult(RogaineTeamMember Member, TeamMemberReadout? Readout,
    IReadOnlyDictionary<int, CardPunch> Controls);

internal sealed record TeamControlResult(int Code, int Points, bool Counted);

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
            var punches = new Dictionary<int, CardPunch>();
            if (readout is not null)
            {
                foreach (var punch in readout.Punches)
                {
                    if (allowed.Contains(punch.Code) && !(punch.Time < start || punch.Time > readout.Finish))
                        punches.TryAdd(punch.Code, punch);
                }
            }
            return new TeamMemberResult(member, readout, punches);
        }).ToArray();

        var controls = codes.Select(code => new TeamControlResult(code,
            pointsByCode.GetValueOrDefault(code, RogaineRules.DefaultControlPoints),
            members.Length > 0 && members.All(member => member.Controls.ContainsKey(code)))).ToArray();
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
}
