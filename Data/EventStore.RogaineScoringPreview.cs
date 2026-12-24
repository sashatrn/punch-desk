using PunchDesk.Reports;

namespace PunchDesk.Data;

public sealed partial class EventStore
{
    internal (StageResultsReport Before, StageResultsReport After)? CompareRogaineScoring(long eventId, ScoringRule proposal)
    {
        if (proposal.Rogaine is not { } rules)
            throw new RegistrationException("Для перегляду виберіть правило рогейну.");
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        if (ReadResultsCompetition(connection, transaction, eventId) is not { Rogaine: { } } competition)
            return null;
        if ((proposal.Type == ScoringRuleType.Team) != competition.IsTeamRogaine)
            throw new RegistrationException("Виберіть правило для відповідного формату рогейну.");
        var stage = GetStageId(connection, transaction, eventId);
        var draft = competition with { Rogaine = rules };
        if (competition.IsTeamRogaine)
            return (StageResultsReport.From(ReadTeamRogaineSnapshot(connection, transaction, competition, stage)),
                StageResultsReport.From(ReadTeamRogaineSnapshot(connection, transaction, draft, stage)));
        var readouts = ReadStageReadouts(connection, transaction, competition, stage);
        var points = ReadRogainePoints(connection, transaction, eventId);
        return (StageResultsReport.From(IndividualResults.Build(competition, readouts, points)),
            StageResultsReport.From(IndividualResults.Build(draft, readouts, points)));
    }
}
