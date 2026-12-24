namespace PunchDesk.Data;

internal enum TeamRogaineStatus { WaitingForReadouts, MissingStart, MissingFinish, InvalidTime, NoCourse, OverTime, Ok }
internal enum TeamControlStatus { Missing, Counted, IntervalExceeded, MissingTime }

internal sealed record TeamMemberReadout(long Id, DateTimeOffset? Finish, List<CardPunch> Punches)
{
    internal bool Simulated { get; init; }
}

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
    internal int? TimeLimitMinutes { get; init; }
}

internal sealed record TeamRogaineSnapshot(Competition Competition, IReadOnlyList<TeamRogaineResult> Teams);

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
            status, members, controls, collected, score)
        {
            TimeLimitMinutes = course?.TimeLimitMinutes
        };
    }

    internal static IEnumerable<(TeamRogaineResult Result, int? Place)> RankGroup(IEnumerable<TeamRogaineResult> results)
    {
        static (long? Points, long? Seconds) RankingKey(TeamRogaineResult result) => result.Score is { } score
            ? (score.Net, IndividualResults.RoundSeconds(result.Elapsed!.Value)) : (null, null);

        var previous = (Points: (long?)null, Seconds: (long?)null);
        var rank = 0;
        var position = 0;
        var sorted = results.Select(result => (Result: result, Key: RankingKey(result)))
            .OrderByDescending(row => row.Key.Points).ThenBy(row => row.Key.Seconds).ThenBy(row => row.Result.Team.Number);
        foreach (var (result, key) in sorted)
        {
            position++;
            if (key != previous)
                rank = position;
            previous = key;
            yield return (result, key.Points.HasValue ? rank : null);
        }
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
