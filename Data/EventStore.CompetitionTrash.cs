using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

public sealed partial class EventStore
{
    private static void InitializeCompetitionTrash(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var column = Command(connection, "SELECT COUNT(*) FROM pragma_table_info('competitions') WHERE name = 'is_trashed'");
        column.Transaction = transaction;
        if (column.ExecuteScalar() is 0L)
        {
            using var migrate = Command(connection, """
                ALTER TABLE competitions ADD COLUMN is_trashed INTEGER NOT NULL DEFAULT 0 CHECK(is_trashed IN (0, 1))
                """);
            migrate.Transaction = transaction;
            migrate.ExecuteNonQuery();
        }

        // An old live-results address must never point to a different competition after permanent deletion.
        using var sequence = Command(connection, """
            CREATE TABLE IF NOT EXISTS competition_id_sequence (id INTEGER PRIMARY KEY CHECK(id = 1), last_id INTEGER NOT NULL);
            INSERT OR IGNORE INTO competition_id_sequence(id, last_id) SELECT 1, COALESCE(MAX(id), 0) FROM competitions;
            """);
        sequence.Transaction = transaction;
        sequence.ExecuteNonQuery();
    }

    internal IReadOnlyList<Competition> GetTrashedCompetitions() => Read($"""
        SELECT {CompetitionColumns} FROM competitions c LEFT JOIN rogaine_rules rules ON rules.competition_id = c.id
        WHERE c.is_trashed = 1 ORDER BY c.race_date DESC, c.id DESC
        """, ReadCompetition);

    internal bool IsCompetitionActive(long eventId)
    {
        using var connection = Open();
        using var command = Command(connection, "SELECT 1 FROM competitions WHERE id = $event AND is_trashed = 0", ("$event", eventId));
        return command.ExecuteScalar() is 1L;
    }

    internal void SetCompetitionTrashed(long eventId, bool trashed)
    {
        using var connection = Open();
        using var command = Command(connection, """
            UPDATE competitions SET is_trashed = $trashed WHERE id = $event AND is_trashed <> $trashed
            """, ("$event", eventId), ("$trashed", trashed));
        if (command.ExecuteNonQuery() != 1)
            throw new RegistrationException("Стан змагання вже змінився або його немає в базі.");
        NotifyResultsChanged(eventId);
    }

    internal void PermanentlyDeleteCompetition(long eventId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var state = Command(connection, "SELECT 1 FROM competitions WHERE id = $event AND is_trashed = 1", ("$event", eventId));
        state.Transaction = transaction;
        if (state.ExecuteScalar() is not 1L)
            throw new RegistrationException("Змагання вже немає в кошику.");

        using var delete = Command(connection, """
            DELETE FROM team_rogaine_settings WHERE competition_id = $event;
            DELETE FROM relay_competitions WHERE competition_id = $event;
            DELETE FROM card_readouts WHERE competition_id = $event;
            DELETE FROM participants WHERE competition_id = $event;
            DELETE FROM race_classes WHERE competition_id = $event;
            DELETE FROM courses WHERE competition_id = $event;
            DELETE FROM control_points WHERE competition_id = $event;
            DELETE FROM competitions WHERE id = $event;
            """, ("$event", eventId));
        delete.Transaction = transaction;
        delete.ExecuteNonQuery();
        transaction.Commit();
        NotifyResultsChanged(eventId);
    }
}
