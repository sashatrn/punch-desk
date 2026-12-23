using System.Globalization;
using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

internal sealed record CompetitionStage(long Id, long CompetitionId, int Number, string Name, DateOnly Date);

public sealed partial class EventStore
{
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
        """, row => new CompetitionStage(row.GetInt64(0), row.GetInt64(1), row.GetInt32(2), row.GetString(3),
            DateOnly.ParseExact(row.GetString(4), "yyyy-MM-dd", CultureInfo.InvariantCulture)), ("$event", eventId));

    private static long GetFirstStageId(SqliteConnection connection, SqliteTransaction transaction, long eventId)
    {
        using var stage = Command(connection, "SELECT id FROM competition_stages WHERE competition_id = $event AND stage_number = 1",
            ("$event", eventId));
        stage.Transaction = transaction;
        return stage.ExecuteScalar() is long id ? id : throw new RegistrationException("Змагання або його перший етап відсутні в базі.");
    }
}
