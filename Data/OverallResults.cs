namespace PunchDesk.Data;

internal sealed record OverallStage(CompetitionStage Stage, bool Included, bool Finished);
internal sealed record OverallResultsSettings(ResultScoring Scoring, IReadOnlyList<OverallStage> Stages)
{
    internal ScoringRule? Rule { get; init; }
}
internal sealed record OverallParticipant(long Id, string Name, string Club, long ClassId, string ClassName);
internal sealed record OverallStageResults(OverallStage Stage, ResultSnapshot Results, IReadOnlySet<long> Entrants);
internal sealed record OverallResultsSnapshot(Competition Competition, ResultScoring Scoring, bool Simulated,
    IReadOnlyList<OverallStage> Stages, IReadOnlyList<OverallResultGroup> Groups)
{
    internal ScoringRule? Rule { get; init; }
    internal string? ScoringError { get; init; }
}
internal sealed record OverallResultGroup(string Name, IReadOnlyList<OverallResult> Rows);
internal sealed record OverallStageResult(IndividualResult? Result, bool Entered);
internal sealed record OverallResult(string Name, string Club, IReadOnlyList<OverallStageResult> StageResults,
    int Completed, long? Total, int? Place = null);

internal static class OverallResults
{
    public static OverallResultsSnapshot Build(Competition competition, ResultScoring scoring,
        IReadOnlyList<OverallStageResults> stages, IReadOnlyList<OverallParticipant> participants, ScoringRule? rule = null)
    {
        var resultsByStage = stages.Select(stage => stage.Results.Groups.SelectMany(group => group.Rows)
            .ToDictionary(row => row.ParticipantId)).ToArray();
        var byTime = scoring == ResultScoring.None && rule is null;
        var scoringError = stages.FirstOrDefault(stage => stage.Results.ScoringError is not null);
        var groups = participants.GroupBy(participant => participant.ClassId)
            .Select(group =>
            {
                var results = group.Select(BuildRow)
                    .OrderBy(row => row.Total is null)
                    .ThenBy(row => byTime ? row.Total : -row.Total)
                    .ThenBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ToArray();

                long? previous = null;
                var place = 0;
                for (var index = 0; index < results.Length && results[index].Total is long total; index++)
                {
                    if (total != previous)
                        place = index + 1;
                    previous = total;
                    results[index] = results[index] with { Place = place };
                }

                return new OverallResultGroup(group.First().ClassName, results);
            }).OrderBy(group => group.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        return new OverallResultsSnapshot(competition, scoring, stages.Any(stage => stage.Results.HasSimulatedResults),
            stages.Select(stage => stage.Stage).ToArray(), groups)
        {
            Rule = rule,
            ScoringError = scoringError is null ? null : $"{scoringError.Stage.Stage.Name} · {scoringError.Results.ScoringError}"
        };

        OverallResult BuildRow(OverallParticipant participant)
        {
            var cells = stages.Select((stage, index) => new OverallStageResult(
                resultsByStage[index].GetValueOrDefault(participant.Id), stage.Entrants.Contains(participant.Id))).ToArray();
            var valid = cells.Select(cell => cell.Result).OfType<IndividualResult>()
                .Where(result => result.Status == ReadoutStatus.Ok).ToArray();
            long? total = byTime
                ? (valid.Length == cells.Length ? valid.Sum(result => IndividualResults.RoundSeconds(result.Elapsed!.Value)) : null)
                : (scoringError is null && valid.Length > 0 ? valid.Sum(result => (long)(result.Points ?? 0)) : null);
            return new OverallResult(participant.Name, participant.Club, cells, valid.Length, total);
        }
    }
}
