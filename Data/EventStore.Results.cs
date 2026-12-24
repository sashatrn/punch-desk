using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

public sealed partial class EventStore
{
    private event Action<long>? _resultsChanged;
    internal event Action<long>? ResultsChanged
    {
        add => (_root ?? this)._resultsChanged += value;
        remove => (_root ?? this)._resultsChanged -= value;
    }

    private void NotifyResultsChanged(long eventId) => (_root ?? this)._resultsChanged?.Invoke(eventId);

    private static void InitializeResults(SqliteConnection connection, SqliteTransaction transaction)
    {
        foreach (var name in new[] { "result_scoring", "team_scoring" })
        {
            using var column = Command(connection, "SELECT COUNT(*) FROM pragma_table_info('competitions') WHERE name = $name", ("$name", name));
            column.Transaction = transaction;
            if (column.ExecuteScalar() is not 0L)
                continue;

            using var migrate = Command(connection, $"ALTER TABLE competitions ADD COLUMN {name} TEXT NOT NULL DEFAULT 'none'");
            migrate.Transaction = transaction;
            migrate.ExecuteNonQuery();
        }

        using var category = Command(connection, "SELECT COUNT(*) FROM pragma_table_info('race_classes') WHERE name = 'team_category'");
        category.Transaction = transaction;
        if (category.ExecuteScalar() is 0L)
        {
            using var migrate = Command(connection, """
                ALTER TABLE race_classes ADD COLUMN team_category INTEGER NOT NULL DEFAULT 0 CHECK(team_category BETWEEN 0 AND 6)
                """);
            migrate.Transaction = transaction;
            migrate.ExecuteNonQuery();
        }
    }

    public void SetResultScoring(long eventId, ResultScoring scoring) => SetResultScoring(eventId, scoring, null);

    internal void SetResultScoring(long eventId, ResultScoring scoring, TeamScoring? teamScoring)
    {
        var code = scoring switch
        {
            ResultScoring.None => "none",
            ResultScoring.ThousandPoints => "regular",
            ResultScoring.SideBySide => "side-by-side",
            ResultScoring.Military => "military",
            _ => throw new ArgumentOutOfRangeException(nameof(scoring))
        };
        var teamCode = teamScoring switch
        {
            null => null,
            TeamScoring.None => "none",
            TeamScoring.SideBySide => "side-by-side",
            TeamScoring.Military => "military",
            _ => throw new ArgumentOutOfRangeException(nameof(teamScoring))
        };
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        if (ReadAppliedScoringRules(connection, transaction, eventId) is { } active)
            WriteAppliedScoringRules(connection, transaction, eventId, new AppliedScoringRules(BuiltInScoringRules.Individual(scoring),
                teamScoring is { } method ? BuiltInScoringRules.Team(method) : active.Team));
        else
        {
            using var command = Command(connection, """
                UPDATE competitions SET result_scoring = $scoring, team_scoring = COALESCE($teamScoring, team_scoring)
                WHERE id = $event AND is_trashed = 0
                """, ("$scoring", code), ("$teamScoring", teamCode), ("$event", eventId));
            command.Transaction = transaction;
            if (command.ExecuteNonQuery() != 1)
                throw new RegistrationException("Змагання вже немає в базі.");
        }
        transaction.Commit();
        NotifyResultsChanged(eventId);
    }

    private static ResultScoring ReadScoring(string code) => code switch
    {
        "none" => ResultScoring.None,
        "regular" => ResultScoring.ThousandPoints,
        "side-by-side" => ResultScoring.SideBySide,
        "military" => ResultScoring.Military,
        _ => throw new RegistrationException($"Невідоме правило нарахування балів «{code}».")
    };

    private static TeamScoring ReadTeamScoring(string code) => code switch
    {
        "none" => TeamScoring.None,
        "side-by-side" => TeamScoring.SideBySide,
        "military" => TeamScoring.Military,
        _ => throw new RegistrationException($"Невідомий метод командного заліку «{code}».")
    };

    internal ResultSnapshot? GetResults(long eventId) => GetResults(eventId, null);

    internal ResultGroup? GetParticipantGroupResults(long eventId, long participantId) =>
        GetResults(eventId, participantId)?.Groups.SingleOrDefault();

    private ResultSnapshot? GetResults(long eventId, long? participantId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        if (ReadResultsCompetition(connection, transaction, eventId) is not { IsTeamRogaine: false } competition)
            return null;

        var stageId = GetStageId(connection, transaction, eventId);
        using (var stage = Command(connection, """
            SELECT id, competition_id, stage_number, name, race_date FROM competition_stages
            WHERE id = $stage AND (SELECT COUNT(*) FROM competition_stages WHERE competition_id = $event) > 1
            """, ("$stage", stageId), ("$event", eventId)))
        {
            stage.Transaction = transaction;
            using var row = stage.ExecuteReader();
            if (row.Read())
                competition = ReadStage(row).ReportCompetition(competition);
        }

        return ReadStageResults(connection, transaction, competition, stageId, participantId);
    }

    private static Competition? ReadResultsCompetition(SqliteConnection connection, SqliteTransaction transaction, long eventId)
    {
        using var query = Command(connection, $"""
            SELECT {CompetitionColumns} FROM competitions c LEFT JOIN rogaine_rules rules ON rules.competition_id = c.id
            WHERE c.id = $event AND c.is_trashed = 0
            """,
            ("$event", eventId));
        query.Transaction = transaction;
        Competition competition;
        using (var reader = query.ExecuteReader())
        {
            if (!reader.Read())
                return null;
            competition = ReadCompetition(reader);
        }
        return ReadAppliedScoringRules(connection, transaction, eventId) is { } rules
            ? competition with { Rules = rules, Scoring = BuiltInScoringRules.IndividualMethod(rules.Individual),
                TeamScoring = BuiltInScoringRules.TeamMethod(rules.Team) }
            : competition;
    }

    private static ResultSnapshot ReadStageResults(SqliteConnection connection, SqliteTransaction transaction,
        Competition competition, long stageId, long? participantId = null)
    {
        var rogainePoints = competition.Rogaine is null ? null : ReadRogainePoints(connection, transaction, competition.Id);
        return IndividualResults.Build(competition, ReadStageReadouts(connection, transaction, competition, stageId, participantId), rogainePoints);
    }

    private static List<ResultReadout> ReadStageReadouts(SqliteConnection connection, SqliteTransaction transaction,
        Competition competition, long stageId, long? participantId = null)
    {
        var readouts = new List<ResultReadout>();
        using var command = Command(connection, """
            WITH event_courses AS MATERIALIZED (SELECT * FROM course_sequences WHERE competition_id = $event)
            SELECT r.id, p.id, p.family_name || ' ' || p.given_name, COALESCE(club.name, ''),
                   g.id, g.name, c.id, c.name, c.controls, c.control_names, c.length_meters, c.time_limit_minutes, r.start_at, r.finish_at,
                   s.readout_id IS NOT NULL, punch.code, punch.punched_at, g.team_category, category.category_id
            FROM card_readouts r
            JOIN participants p ON p.id = r.participant_id AND p.competition_id = r.competition_id
            LEFT JOIN clubs club ON club.id = p.club_id
            JOIN race_classes g ON g.id = p.class_id AND g.competition_id = p.competition_id
            JOIN stage_group_courses sc ON sc.class_id = g.id AND sc.stage_id = r.stage_id
            JOIN event_courses c ON c.id = sc.course_id AND c.competition_id = g.competition_id
            LEFT JOIN simulated_readouts s ON s.readout_id = r.id
            LEFT JOIN scoring_class_categories category ON category.class_id = g.id AND category.rule_id = $rule
            LEFT JOIN card_punches punch ON punch.readout_id = r.id
            WHERE r.competition_id = $event AND r.stage_id = $stage AND r.is_deleted = 0 AND p.is_archived = 0
                AND NOT EXISTS (SELECT 1 FROM stage_participant_exclusions e WHERE e.stage_id = $stage AND e.participant_id = p.id)
                AND ($participant IS NULL OR g.id = (
                    SELECT class_id FROM participants WHERE competition_id = $event AND id = $participant AND is_archived = 0
                ))
            ORDER BY g.name, r.received_at DESC, r.id DESC, punch.position
            """, ("$event", competition.Id), ("$participant", participantId), ("$stage", stageId), ("$rule", competition.Rules?.Team?.Id));
        command.Transaction = transaction;
        using var rows = command.ExecuteReader();
        ResultReadout? readout = null;
        while (rows.Read())
        {
            var id = rows.GetInt64(0);
            if (readout?.Id != id)
            {
                var course = ReadCourse(rows, 6);
                readout = new ResultReadout(id, rows.GetInt64(1), rows.GetString(2), rows.GetString(3),
                    rows.GetInt64(4), rows.GetString(5), course, ReadTimestamp(rows, 12), ReadTimestamp(rows, 13),
                    rows.GetBoolean(14), []) { TeamCategory = (TeamCategory)rows.GetInt32(17),
                        ScoringCategoryId = rows.IsDBNull(18) ? null : rows.GetString(18) };
                readouts.Add(readout);
            }

            if (!rows.IsDBNull(15))
                readout.Punches.Add(new CardPunch(rows.GetInt32(15), ReadTimestamp(rows, 16)));
        }

        return readouts;
    }
}
