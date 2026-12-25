namespace PunchDesk.Data;

internal sealed record RelayLegResult(int Number, Course? Course, RelayMember? Member, long? ReadoutId, DateTimeOffset? Start,
    DateTimeOffset? Finish, TimeSpan? Elapsed, TimeSpan? Total, string Status, bool IsIssue);

internal sealed record RelayResult(RelayTeam Team, IReadOnlyList<RelayLegResult> Legs, TimeSpan? Elapsed, string Status)
{
    public int ReadCount => Legs.Count(leg => leg.ReadoutId.HasValue);
}

internal sealed record RelaySnapshot(Competition Competition, IReadOnlyList<RelayGroup> Groups, IReadOnlyList<RelayResult> Teams, bool Simulated);

internal sealed record RelayReadout(long Id, DateTimeOffset? Finish, IReadOnlyList<CardPunch> Punches);

internal static class RelayResults
{
    internal static RelayResult Calculate(RelayTeam team, IReadOnlyList<Course?> courses, DateTimeOffset? groupStart,
        IReadOnlyDictionary<long, RelayReadout> readouts, bool missingAssignment = false)
    {
        var members = team.Members.ToDictionary(member => member.Leg);
        var legs = new List<RelayLegResult>(courses.Count);
        var start = groupStart;
        for (var index = 0; index < courses.Count; index++)
        {
            var number = index + 1;
            var member = members.GetValueOrDefault(number);
            var readout = member is null ? null : readouts.GetValueOrDefault(member.ParticipantId);
            var course = courses[index];
            var finish = readout?.Finish;
            var elapsed = finish - start;
            var total = finish - groupStart;
            var assessment = ReadoutAssessment.Evaluate(member is not null, course, start, finish, readout?.Punches ?? []);
            var errors = assessment.Comparison.Where(row => row.Match is PunchMatch.Missing or PunchMatch.OutOfOrder)
                .Select(row => row.ExpectedName).OfType<string>().ToArray();
            var (status, issue) = (member, course, readout, finish, start) switch
            {
                (null, _, _, _, _) => ("Учасника не призначено", false),
                (_, null, _, _, _) => (missingAssignment ? "Варіант не призначено" : "Дистанцію не призначено", true),
                (_, _, null, _, _) => ("Очікує зчитку", false),
                (_, _, _, null, _) => ("Бракує фінішу", true),
                _ when errors.Length > 0 => ($"Помилки КП · {string.Join(", ", errors)}", true),
                (_, _, _, _, null) when groupStart is null => ("Спільний старт не задано", false),
                (_, _, _, _, null) => ("Очікує передачу естафети", false),
                _ when assessment.Status == ReadoutStatus.InvalidTime => ("Фініш має бути після старту етапу", true),
                _ when assessment.Status == ReadoutStatus.Disqualified => ("Перевищення часу", true),
                _ => ("OK", false)
            };
            legs.Add(new RelayLegResult(number, course, member, readout?.Id, start, finish,
                elapsed > TimeSpan.Zero ? elapsed : null, total > TimeSpan.Zero ? total : null, status, issue));
            start = finish;
        }

        var problem = legs.FirstOrDefault(leg => leg.IsIssue) ?? legs.FirstOrDefault(leg => leg.Status != "OK");
        return problem is null && legs.LastOrDefault()?.Total is { } duration
            ? new RelayResult(team, legs, duration, "OK")
            : new RelayResult(team, legs, null, problem is null ? "Етапи не задано" : $"Етап {problem.Number} · {problem.Status}");
    }
}
