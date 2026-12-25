using System.Globalization;
using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

internal sealed record CompetitionStage(long Id, long CompetitionId, int Number, string Name, DateOnly Date)
{
    public string DisplayName => $"{Name} · {Date:dd.MM.yyyy}";

    internal Competition ReportCompetition(Competition competition) => competition with
    {
        Name = $"{competition.Name} · {Name}", Date = Date
    };
}

public sealed partial class EventStore
{
    private readonly CompetitionStage? _stage;
    private readonly EventStore? _root;

    private EventStore(EventStore root, CompetitionStage stage)
    {
        _root = root._root ?? root;
        _connectionString = root._connectionString;
        _stage = stage;
    }

    internal EventStore ForStage(CompetitionStage stage) => new(this, stage);

    internal CompetitionStage AddStage(long eventId, string name, DateOnly date)
    {
        name = Required(name, "Введіть назву етапу.");
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        if (ReadResultsCompetition(connection, transaction, eventId) is { IsRelay: true })
            throw new RegistrationException("Естафета проводиться в один день. Етапи естафети налаштовуються в розділі «Команди».");
        if (ReadResultsCompetition(connection, transaction, eventId)?.Rogaine is not null)
            throw new RegistrationException("Рогейн проводиться в один етап.");
        using var insert = Command(connection, """
            INSERT INTO competition_stages(competition_id, stage_number, name, race_date)
            SELECT $event, (SELECT COALESCE(MAX(stage_number), 0) + 1 FROM competition_stages WHERE competition_id = $event), $name, $date
            WHERE EXISTS (SELECT 1 FROM competitions WHERE id = $event AND is_trashed = 0)
            RETURNING id, competition_id, stage_number, name, race_date
            """, ("$event", eventId), ("$name", name), ("$date", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        insert.Transaction = transaction;
        CompetitionStage stage;
        using (var row = insert.ExecuteReader())
        {
            if (!row.Read())
                throw new RegistrationException("Змагання вже немає серед доступних.");
            stage = ReadStage(row);
        }
        transaction.Commit();
        NotifyResultsChanged(eventId);
        return stage;
    }

    private static void InitializeStages(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var stages = Command(connection, """
            CREATE TABLE IF NOT EXISTS competition_stages (
                id INTEGER PRIMARY KEY,
                competition_id INTEGER NOT NULL REFERENCES competitions(id) ON DELETE CASCADE,
                stage_number INTEGER NOT NULL CHECK(stage_number >= 1),
                name TEXT NOT NULL,
                race_date TEXT NOT NULL,
                UNIQUE(competition_id, stage_number)
            );
            CREATE TABLE IF NOT EXISTS stage_participant_exclusions (
                stage_id INTEGER NOT NULL REFERENCES competition_stages(id) ON DELETE CASCADE,
                participant_id INTEGER NOT NULL REFERENCES participants(id) ON DELETE CASCADE,
                PRIMARY KEY(stage_id, participant_id)
            );
            INSERT INTO competition_stages(competition_id, stage_number, name, race_date)
            SELECT id, 1, 'Етап 1', race_date FROM competitions WHERE true
            ON CONFLICT(competition_id, stage_number) DO NOTHING;
            """);
        stages.Transaction = transaction;
        stages.ExecuteNonQuery();

        foreach (var table in new[] { "courses", "card_readouts", "participant_starts", "start_protocol_preferences",
                     "start_group_priorities", "start_group_minimum_intervals" })
        {
            using var column = Command(connection, "SELECT COUNT(*) FROM pragma_table_info($table) WHERE name = 'stage_id'", ("$table", table));
            column.Transaction = transaction;
            if (column.ExecuteScalar() is not 0L)
                continue;

            var competition = table == "participant_starts"
                ? "(SELECT competition_id FROM participants WHERE id = source.participant_id)"
                : "source.competition_id";
            using var migrate = Command(connection, $"""
                ALTER TABLE {table} ADD COLUMN stage_id INTEGER REFERENCES competition_stages(id);
                UPDATE {table} AS source SET stage_id = (
                    SELECT id FROM competition_stages WHERE competition_id = {competition} AND stage_number = 1
                );
                """);
            migrate.Transaction = transaction;
            migrate.ExecuteNonQuery();
        }
    }

    internal IReadOnlyList<CompetitionStage> GetStages(long eventId) => Read("""
        SELECT id, competition_id, stage_number, name, race_date
        FROM competition_stages WHERE competition_id = $event ORDER BY stage_number
        """, ReadStage, ("$event", eventId));

    private static CompetitionStage ReadStage(SqliteDataReader row) => new(row.GetInt64(0), row.GetInt64(1), row.GetInt32(2), row.GetString(3),
        DateOnly.ParseExact(row.GetString(4), "yyyy-MM-dd", CultureInfo.InvariantCulture));

    private long GetStageId(SqliteConnection connection, SqliteTransaction? transaction, long eventId)
    {
        using var stage = Command(connection, """
            SELECT id FROM competition_stages WHERE competition_id = $event
                AND (($selected IS NULL AND stage_number = 1) OR id = $selected)
            """, ("$event", eventId), ("$selected", _stage?.CompetitionId == eventId ? _stage.Id : null));
        stage.Transaction = transaction;
        return stage.ExecuteScalar() is long id ? id : throw new RegistrationException("Етапу немає в цьому змаганні.");
    }

    private (string, object?) StageParameter(long eventId) => ("$stage", _stage is { CompetitionId: var id } && id == eventId
        ? _stage.Id : GetStages(eventId).FirstOrDefault()?.Id);

    internal IReadOnlyList<long> GetExcludedStageParticipants(long eventId) => Read("""
        SELECT participant_id FROM stage_participant_exclusions WHERE stage_id = $stage
        """, row => row.GetInt64(0), StageParameter(eventId));

    internal void SetStageParticipation(long eventId, long participantId, bool included)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var stageId = GetStageId(connection, transaction, eventId);
        using var command = Command(connection, included ? """
            DELETE FROM stage_participant_exclusions WHERE stage_id = $stage AND participant_id = $participant
            """ : """
            INSERT INTO stage_participant_exclusions(stage_id, participant_id)
            SELECT $stage, id FROM participants WHERE id = $participant AND competition_id = $event AND is_archived = 0
            ON CONFLICT(stage_id, participant_id) DO NOTHING
            """, ("$stage", stageId), ("$participant", participantId), ("$event", eventId));
        command.Transaction = transaction;
        command.ExecuteNonQuery();
        transaction.Commit();
        NotifyResultsChanged(eventId);
    }
}
