using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

internal sealed record Club(long Id, string Name, long ParticipantCount)
{
    public override string ToString() => Name;
}

public sealed partial class EventStore
{
    private static void InitializeClubs(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var schema = Command(connection, """
            CREATE TABLE IF NOT EXISTS clubs (
                id INTEGER PRIMARY KEY,
                competition_id INTEGER NOT NULL REFERENCES competitions(id) ON DELETE CASCADE,
                name TEXT NOT NULL COLLATE UNICODE_NOCASE CHECK(length(name) > 0),
                UNIQUE(competition_id, name)
            );
            """);
        schema.Transaction = transaction;
        schema.ExecuteNonQuery();

        using var column = Command(connection, "SELECT COUNT(*) FROM pragma_table_info('participants') WHERE name = 'club'");
        column.Transaction = transaction;
        if (column.ExecuteScalar() is 1L)
        {
            connection.CreateFunction<string?, string>("trim_club_name", Clean, isDeterministic: true);
            using var migration = Command(connection, """
                ALTER TABLE participants ADD COLUMN club_id INTEGER REFERENCES clubs(id);
                INSERT INTO clubs(competition_id, name)
                SELECT competition_id, trim_club_name(club) FROM participants
                WHERE trim_club_name(club) <> '' ORDER BY id
                ON CONFLICT(competition_id, name) DO NOTHING;
                UPDATE participants AS p SET club_id = (
                    SELECT c.id FROM clubs c WHERE c.competition_id = p.competition_id AND c.name = trim_club_name(p.club)
                );
                ALTER TABLE participants DROP COLUMN club;
                """);
            migration.Transaction = transaction;
            migration.ExecuteNonQuery();
        }

        using var index = Command(connection, """
            CREATE INDEX IF NOT EXISTS participants_by_club ON participants(club_id, is_archived);
            """);
        index.Transaction = transaction;
        index.ExecuteNonQuery();
    }

    internal IReadOnlyList<Club> GetClubs(long eventId) => Read("""
        SELECT c.id, c.name, (
            SELECT COUNT(*) FROM participants p WHERE p.club_id = c.id AND p.is_archived = 0
        )
        FROM clubs c WHERE c.competition_id = $event ORDER BY c.name
        """, row => new Club(row.GetInt64(0), row.GetString(1), row.GetInt64(2)), ("$event", eventId));

    internal long SaveClub(long eventId, long? clubId, string? name)
    {
        name = Required(name ?? "", "Введіть назву клубу.");
        using var connection = Open();
        using var command = Command(connection, clubId.HasValue ? """
            UPDATE clubs SET name = $name WHERE id = $club AND competition_id = $event
                AND EXISTS (SELECT 1 FROM competitions WHERE id = $event AND is_trashed = 0)
            RETURNING id
            """ : """
            INSERT INTO clubs(competition_id, name)
            SELECT id, $name FROM competitions WHERE id = $event AND is_trashed = 0
            RETURNING id
            """, ("$event", eventId), ("$name", name));
        if (clubId.HasValue)
            command.Parameters.AddWithValue("$club", clubId.Value);
        long id;
        try
        {
            id = command.ExecuteScalar() is long saved ? saved
                : throw new RegistrationException("Клуб або змагання вже недоступні.");
        }
        catch (SqliteException error) when (error.SqliteExtendedErrorCode == UniqueConstraint)
        {
            throw new RegistrationException("Клуб із такою назвою вже є у змаганні.");
        }

        NotifyResultsChanged(eventId);
        return id;
    }

    private static long? ResolveParticipantClub(SqliteConnection connection, SqliteTransaction transaction,
        long eventId, ParticipantRow row)
    {
        if (row.ClubId is long clubId)
        {
            using var club = Command(connection, "SELECT id FROM clubs WHERE competition_id = $event AND id = $club",
                ("$event", eventId), ("$club", clubId));
            club.Transaction = transaction;
            return club.ExecuteScalar() is long existing ? existing
                : throw new RegistrationException("Виберіть клуб цього змагання.");
        }

        var name = Clean(row.Club);
        if (name.Length == 0)
            return null;

        using (var create = Command(connection, """
            INSERT INTO clubs(competition_id, name) VALUES ($event, $name)
            ON CONFLICT(competition_id, name) DO NOTHING RETURNING id
            """, ("$event", eventId), ("$name", name)))
        {
            create.Transaction = transaction;
            if (create.ExecuteScalar() is long created)
                return created;
        }

        using var find = Command(connection, "SELECT id FROM clubs WHERE competition_id = $event AND name = $name",
            ("$event", eventId), ("$name", name));
        find.Transaction = transaction;
        return (long)find.ExecuteScalar()!;
    }
}
