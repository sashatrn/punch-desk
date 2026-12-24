using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

public sealed partial class EventStore
{
    private static void InitializeOverallResults(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = Command(connection, """
            CREATE TABLE IF NOT EXISTS overall_result_methods (
                competition_id INTEGER PRIMARY KEY REFERENCES competitions(id) ON DELETE CASCADE,
                scoring INTEGER NOT NULL CHECK(scoring BETWEEN 0 AND 3)
            );
            CREATE TABLE IF NOT EXISTS overall_result_stages (
                stage_id INTEGER PRIMARY KEY REFERENCES competition_stages(id) ON DELETE CASCADE,
                included INTEGER NOT NULL CHECK(included IN (0, 1)),
                finished INTEGER NOT NULL CHECK(finished IN (0, 1))
            );
            CREATE TABLE IF NOT EXISTS overall_scoring_rules (
                competition_id INTEGER PRIMARY KEY REFERENCES competitions(id) ON DELETE CASCADE,
                source TEXT NOT NULL
            );
            """);
        command.Transaction = transaction;
        command.ExecuteNonQuery();
    }

    internal OverallResultsSettings GetOverallResultsSettings(long eventId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadOverallResultsSettings(connection, transaction, eventId);
    }

    private static OverallResultsSettings ReadOverallResultsSettings(SqliteConnection connection, SqliteTransaction transaction,
        long eventId)
    {
        using var command = Command(connection, """
            SELECT s.id, s.competition_id, s.stage_number, s.name, s.race_date,
                   COALESCE(o.included, 1), COALESCE(o.finished, 0), COALESCE(m.scoring, 0), r.source
            FROM competition_stages s
            JOIN competitions c ON c.id = s.competition_id AND c.is_trashed = 0
            LEFT JOIN overall_result_stages o ON o.stage_id = s.id
            LEFT JOIN overall_result_methods m ON m.competition_id = s.competition_id
            LEFT JOIN overall_scoring_rules r ON r.competition_id = s.competition_id
            WHERE s.competition_id = $event
            ORDER BY s.stage_number
            """, ("$event", eventId));
        command.Transaction = transaction;
        using var rows = command.ExecuteReader();
        var stages = new List<OverallStage>();
        var scoring = ResultScoring.None;
        string? source = null;
        while (rows.Read())
        {
            stages.Add(new OverallStage(ReadStage(rows), rows.GetBoolean(5), rows.GetBoolean(6)));
            scoring = (ResultScoring)rows.GetInt32(7);
            source = rows.IsDBNull(8) ? null : rows.GetString(8);
        }

        return new OverallResultsSettings(scoring, stages) { Rule = source is null ? null : DecodeRule(source) };
    }

    internal void SetOverallResultsSettings(long eventId, OverallResultsSettings settings)
    {
        if (!Enum.IsDefined(settings.Scoring))
            throw new ArgumentOutOfRangeException(nameof(settings));
        if (settings.Rule is { Type: not ScoringRuleType.Individual } || settings.Rule is { Individual: null })
            throw new RegistrationException("Для підсумку виберіть індивідуальне правило класичної дистанції.");
        if (!settings.Stages.Any(stage => stage.Included))
            throw new RegistrationException("Виберіть хоча б один етап для підсумку.");

        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var current = ReadOverallResultsSettings(connection, transaction, eventId);
        if (current.Stages.Count < 2 || !current.Stages.Select(stage => stage.Stage.Id).Order()
            .SequenceEqual(settings.Stages.Select(stage => stage.Stage.Id).Order()))
            throw new RegistrationException("Список етапів змінився. Відкрийте налаштування підсумку знову.");

        if (settings.Rule is { } rule)
        {
            var competition = ReadResultsCompetition(connection, transaction, eventId)
                ?? throw new RegistrationException("Змагання вже недоступне.");
            foreach (var stage in settings.Stages.Where(stage => stage.Included))
                if (ReadStageResults(connection, transaction, competition with { Rules = new AppliedScoringRules(rule, null) },
                    stage.Stage.Id).ScoringError is { } error)
                    throw new RegistrationException($"{stage.Stage.Name} · {error}");
        }

        using (var method = Command(connection, """
            INSERT INTO overall_result_methods(competition_id, scoring) VALUES ($event, $scoring)
            ON CONFLICT(competition_id) DO UPDATE SET scoring = excluded.scoring
            """, ("$event", eventId), ("$scoring", (int)settings.Scoring)))
        {
            method.Transaction = transaction;
            method.ExecuteNonQuery();
        }

        using (var snapshot = Command(connection, settings.Rule is null
            ? "DELETE FROM overall_scoring_rules WHERE competition_id = $event"
            : """
              INSERT INTO overall_scoring_rules(competition_id, source) VALUES ($event, $source)
              ON CONFLICT(competition_id) DO UPDATE SET source = excluded.source
              """, ("$event", eventId), ("$source", settings.Rule?.Source)))
        {
            snapshot.Transaction = transaction;
            snapshot.ExecuteNonQuery();
        }

        foreach (var stage in settings.Stages)
        {
            using var update = Command(connection, """
                INSERT INTO overall_result_stages(stage_id, included, finished) VALUES ($stage, $included, $finished)
                ON CONFLICT(stage_id) DO UPDATE SET included = excluded.included, finished = excluded.finished
                """, ("$stage", stage.Stage.Id), ("$included", stage.Included), ("$finished", stage.Finished));
            update.Transaction = transaction;
            update.ExecuteNonQuery();
        }

        transaction.Commit();
        NotifyResultsChanged(eventId);
    }

    internal OverallResultsSnapshot? GetOverallResults(long eventId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        if (ReadResultsCompetition(connection, transaction, eventId) is not { } competition)
            return null;
        var settings = ReadOverallResultsSettings(connection, transaction, eventId);
        if (settings.Stages.Count < 2)
            return null;

        var scoring = competition with { Scoring = settings.Scoring,
            Rules = settings.Rule is { } rule ? new AppliedScoringRules(rule, null) : null };
        var stages = settings.Stages.Where(stage => stage.Included).Select(stage =>
        {
            var snapshot = ReadStageResults(connection, transaction, scoring, stage.Stage.Id);
            return new OverallStageResults(stage, snapshot, ReadStageEntrants(connection, transaction, eventId, stage.Stage.Id));
        }).ToArray();
        var participants = ReadOverallParticipants(connection, transaction, eventId);
        transaction.Commit();

        return OverallResults.Build(competition, settings.Scoring, stages, participants, settings.Rule);
    }

    private static List<OverallParticipant> ReadOverallParticipants(SqliteConnection connection, SqliteTransaction transaction, long eventId)
    {
        using var command = Command(connection, """
            SELECT p.id, p.family_name || ' ' || p.given_name, COALESCE(club.name, ''), g.id, g.name
            FROM participants p
            LEFT JOIN clubs club ON club.id = p.club_id
            JOIN race_classes g ON g.id = p.class_id AND g.competition_id = p.competition_id
            WHERE p.competition_id = $event AND p.is_archived = 0
            """, ("$event", eventId));
        command.Transaction = transaction;
        using var rows = command.ExecuteReader();
        var participants = new List<OverallParticipant>();
        while (rows.Read())
            participants.Add(new(rows.GetInt64(0), rows.GetString(1), rows.GetString(2), rows.GetInt64(3), rows.GetString(4)));
        return participants;
    }

    private static HashSet<long> ReadStageEntrants(SqliteConnection connection, SqliteTransaction transaction, long eventId, long stageId)
    {
        using var command = Command(connection, """
            SELECT p.id
            FROM participants p
            JOIN stage_group_courses sc ON sc.class_id = p.class_id AND sc.stage_id = $stage
            WHERE p.competition_id = $event AND p.is_archived = 0
                AND NOT EXISTS (SELECT 1 FROM stage_participant_exclusions e WHERE e.stage_id = $stage AND e.participant_id = p.id)
            """, ("$event", eventId), ("$stage", stageId));
        command.Transaction = transaction;
        using var rows = command.ExecuteReader();
        var entrants = new HashSet<long>();
        while (rows.Read())
            entrants.Add(rows.GetInt64(0));
        return entrants;
    }
}
