namespace PunchDesk.Data;

public enum ResultScoring { None, ThousandPoints, SideBySide, Military }
public enum TeamScoring { None, SideBySide, Military }

internal sealed record ResultReadout(long Id, long ParticipantId, string Name, string Club, long ClassId,
    string ClassName, Course Course, DateTimeOffset? Start, DateTimeOffset? Finish, bool IsSimulated, List<CardPunch> Punches)
{
    internal TeamCategory TeamCategory { get; init; }
}

internal sealed record ResultSnapshot(Competition Competition, bool HasSimulatedResults, IReadOnlyList<ResultGroup> Groups);

internal sealed record ResultGroup(string Name, IReadOnlyList<IndividualResult> Rows)
{
    internal TeamCategory TeamCategory { get; init; }
    internal int? TimeLimitMinutes { get; init; }
}

internal sealed record IndividualResult(string Name, string Club, ReadoutStatus Status, TimeSpan? Elapsed,
    int? Place = null, TimeSpan? Behind = null, int? Points = null)
{
    internal long ParticipantId { get; init; }
    internal RogaineScore? Rogaine { get; init; }
}

internal static class IndividualResults
{
    internal static long RoundSeconds(TimeSpan duration)
    {
        var (seconds, remainder) = Math.DivRem(duration.Ticks, TimeSpan.TicksPerSecond);
        return remainder >= TimeSpan.TicksPerSecond / 2 ? seconds + 1 : seconds;
    }

    public static ResultSnapshot Build(Competition competition, IReadOnlyList<ResultReadout> newestFirst,
        IReadOnlyDictionary<int, int>? rogainePoints = null)
    {
        var pointsRule = BuiltInScoringRules.Individual(competition.Scoring)?.Individual;
        var pointsForUnplaced = pointsRule?.Unplaced;
        var groups = newestFirst.GroupBy(readout => readout.ClassId).Select(group =>
        {
            var results = group.GroupBy(readout => readout.ParticipantId)
                .Select(history => Evaluate(history.First(), pointsForUnplaced, competition.Rogaine, rogainePoints))
                .OrderBy(result => result.Status != ReadoutStatus.Ok)
                .ThenByDescending(result => result.Rogaine?.Net)
                .ThenBy(result => result.Status == ReadoutStatus.Ok ? (TimeSpan?)RankingTime(result, competition) : null)
                .ThenBy(result => result.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();

            var leader = results[0].Elapsed;
            (long? Score, TimeSpan Time)? previous = null;
            var place = 0;
            for (var index = 0; index < results.Length; index++)
            {
                var result = results[index];
                if (result.Status != ReadoutStatus.Ok)
                    break;

                var elapsed = result.Elapsed!.Value;
                var key = (result.Rogaine?.Net, RankingTime(result, competition));
                if (key != previous)
                    place = index + 1;
                previous = key;

                results[index] = competition.Rogaine is not null ? result with { Place = place } : result with
                {
                    Place = place, Behind = elapsed - leader!.Value,
                    Points = pointsRule?.Score(place, leader.Value, elapsed)
                };
            }

            var first = group.First();
            return new ResultGroup(first.ClassName, results)
            {
                TeamCategory = first.TeamCategory,
                TimeLimitMinutes = first.Course.TimeLimitMinutes
            };
        }).ToArray();

        return new ResultSnapshot(competition, newestFirst.Any(readout => readout.IsSimulated), groups);
    }

    private static TimeSpan RankingTime(IndividualResult result, Competition competition) => competition.Rogaine is not null
        ? TimeSpan.FromSeconds(RoundSeconds(result.Elapsed!.Value)) : result.Elapsed!.Value;

    private static IndividualResult Evaluate(ResultReadout readout, int? pointsForUnplaced, RogaineRules? rogaine,
        IReadOnlyDictionary<int, int>? pointsByCode)
    {
        var assessment = ReadoutAssessment.Evaluate(true, readout.Course, readout.Start, readout.Finish, readout.Punches, rogaine);
        return new IndividualResult(readout.Name, readout.Club, assessment.Status, assessment.Elapsed, Points: pointsForUnplaced)
        {
            ParticipantId = readout.ParticipantId,
            Rogaine = assessment.Status == ReadoutStatus.Ok
                ? assessment.Rogaine?.Score(assessment.Elapsed!.Value, assessment.Comparison, pointsByCode) : null
        };
    }

    internal static int PointsFromPlace(ResultScoring scoring, int? place) => place is not int position ? 0 : scoring is ResultScoring.SideBySide or ResultScoring.Military
        ? BuiltInScoringRules.Individual(scoring)?.Individual?.Score(position, TimeSpan.Zero, TimeSpan.Zero)
            ?? throw new ArgumentOutOfRangeException(nameof(scoring))
        : throw new ArgumentOutOfRangeException(nameof(scoring));
}
