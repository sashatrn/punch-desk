namespace PunchDesk.Data;

public enum ResultScoring { None, ThousandPoints }

internal sealed record ResultReadout(long Id, long ParticipantId, string Name, string Club, long ClassId,
    string ClassName, Course Course, DateTimeOffset? Start, DateTimeOffset? Finish, bool IsSimulated, List<CardPunch> Punches);

internal sealed record ResultSnapshot(Competition Competition, bool HasSimulatedResults, IReadOnlyList<ResultGroup> Groups);

internal sealed record ResultGroup(string Name, IReadOnlyList<IndividualResult> Rows);

internal sealed record IndividualResult(string Name, string Club, ReadoutStatus Status, TimeSpan? Elapsed,
    int? Place = null, TimeSpan? Behind = null, int? Points = null);

internal static class IndividualResults
{
    public static ResultSnapshot Build(Competition competition, IReadOnlyList<ResultReadout> newestFirst)
    {
        var groups = newestFirst.GroupBy(readout => readout.ClassId).Select(group =>
        {
            var results = group.GroupBy(readout => readout.ParticipantId).Select(ChooseResult)
                .OrderBy(result => result.Status != ReadoutStatus.Ok)
                .ThenBy(result => result.Status == ReadoutStatus.Ok ? result.Elapsed : null)
                .ThenBy(result => result.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();

            var leader = results[0].Elapsed;
            TimeSpan? previous = null;
            var place = 0;
            for (var index = 0; index < results.Length; index++)
            {
                var result = results[index];
                if (result.Status != ReadoutStatus.Ok)
                    break;

                var elapsed = result.Elapsed!.Value;
                if (elapsed != previous)
                    place = index + 1;
                previous = elapsed;

                results[index] = result with
                {
                    Place = place, Behind = elapsed - leader!.Value,
                    Points = CalculatePoints(competition.Scoring, leader.Value, elapsed)
                };
            }

            return new ResultGroup(group.First().ClassName, results);
        }).ToArray();

        return new ResultSnapshot(competition, newestFirst.Any(readout => readout.IsSimulated), groups);
    }

    private static IndividualResult ChooseResult(IEnumerable<ResultReadout> newestFirst)
    {
        // A later incomplete or incorrect readout must not displace a valid result.
        IndividualResult? latest = null;
        foreach (var readout in newestFirst)
        {
            var assessment = ReadoutAssessment.Evaluate(true, readout.Course, readout.Start, readout.Finish, readout.Punches);
            var result = new IndividualResult(readout.Name, readout.Club, assessment.Status, assessment.Elapsed);
            if (result.Status == ReadoutStatus.Ok)
                return result;
            latest ??= result;
        }

        return latest!;
    }

    private static int? CalculatePoints(ResultScoring scoring, TimeSpan leader, TimeSpan elapsed) => scoring switch
    {
        ResultScoring.ThousandPoints => (int)Math.Round(1000m * leader.Ticks / elapsed.Ticks, MidpointRounding.AwayFromZero),
        _ => null
    };
}
