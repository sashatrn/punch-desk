using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

internal sealed record Club(long Id, string Name, long ParticipantCount)
{
    public override string ToString() => Name;
}

internal sealed record ClubRemoval(Club Club, long ArchivedParticipants)
{
    public bool HasParticipants => Club.ParticipantCount > 0 || ArchivedParticipants > 0;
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

        using var indexes = Command(connection, """
            CREATE INDEX IF NOT EXISTS participants_by_club ON participants(club_id, is_archived);
            CREATE TABLE IF NOT EXISTS club_id_sequence (id INTEGER PRIMARY KEY CHECK(id = 1), last_id INTEGER NOT NULL);
            INSERT OR IGNORE INTO club_id_sequence(id, last_id) SELECT 1, COALESCE(MAX(id), 0) FROM clubs;
            """);
        indexes.Transaction = transaction;
        indexes.ExecuteNonQuery();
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
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, clubId.HasValue ? """
            UPDATE clubs SET name = $name WHERE id = $club AND competition_id = $event
                AND EXISTS (SELECT 1 FROM competitions WHERE id = $event AND is_trashed = 0)
            RETURNING id
            """ : """
            INSERT INTO clubs(id, competition_id, name)
            SELECT $club, id, $name FROM competitions WHERE id = $event AND is_trashed = 0
            RETURNING id
            """, ("$event", eventId), ("$name", name));
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$club", clubId ?? NextClubId(connection, transaction));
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

        transaction.Commit();
        NotifyResultsChanged(eventId);
        return id;
    }

    internal ClubRemoval GetClubRemoval(long eventId, long clubId)
    {
        using var connection = Open();
        return ReadClubRemoval(connection, null, eventId, clubId);
    }

    internal void DeleteClub(long eventId, ClubRemoval expected, Club? destination)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var current = ReadClubRemoval(connection, transaction, eventId, expected.Club.Id);
        if (current != expected)
            throw new RegistrationException("Дані клубу або кількість учасників змінилися. Відкрийте видалення ще раз.");

        if (current.HasParticipants)
        {
            if (destination is not null && (destination.Id == current.Club.Id ||
                ReadClubRemoval(connection, transaction, eventId, destination.Id).Club.Name != destination.Name))
                throw new RegistrationException("Виберіть інший доступний клуб для перенесення учасників.");

            using var move = Command(connection, """
                UPDATE participants SET club_id = $destination WHERE competition_id = $event AND club_id = $club
                """, ("$destination", destination?.Id), ("$event", eventId), ("$club", current.Club.Id));
            move.Transaction = transaction;
            move.ExecuteNonQuery();
        }

        using var delete = Command(connection, "DELETE FROM clubs WHERE competition_id = $event AND id = $club",
            ("$event", eventId), ("$club", current.Club.Id));
        delete.Transaction = transaction;
        delete.ExecuteNonQuery();
        transaction.Commit();
        NotifyResultsChanged(eventId);
    }

    private static ClubRemoval ReadClubRemoval(SqliteConnection connection, SqliteTransaction? transaction, long eventId, long clubId)
    {
        using var command = Command(connection, """
            SELECT c.id, c.name, COUNT(p.id) FILTER (WHERE p.is_archived = 0), COUNT(p.id) FILTER (WHERE p.is_archived = 1)
            FROM clubs c
            JOIN competitions event ON event.id = c.competition_id AND event.is_trashed = 0
            LEFT JOIN participants p ON p.competition_id = c.competition_id AND p.club_id = c.id
            WHERE c.competition_id = $event AND c.id = $club
            GROUP BY c.id
            """, ("$event", eventId), ("$club", clubId));
        command.Transaction = transaction;
        using var row = command.ExecuteReader();
        if (!row.Read())
            throw new RegistrationException("Клубу немає в цьому змаганні.");
        return new ClubRemoval(new Club(row.GetInt64(0), row.GetString(1), row.GetInt64(2)), row.GetInt64(3));
    }

    // A stale participant form must not acquire a different club when a deleted ID would be reused.
    private static long NextClubId(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var next = Command(connection, "UPDATE club_id_sequence SET last_id = last_id + 1 RETURNING last_id");
        next.Transaction = transaction;
        return (long)next.ExecuteScalar()!;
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

        using (var find = Command(connection, "SELECT id FROM clubs WHERE competition_id = $event AND name = $name",
                   ("$event", eventId), ("$name", name)))
        {
            find.Transaction = transaction;
            if (find.ExecuteScalar() is long existing)
                return existing;
        }

        var id = NextClubId(connection, transaction);
        using var create = Command(connection, "INSERT INTO clubs(id, competition_id, name) VALUES ($id, $event, $name)",
            ("$id", id), ("$event", eventId), ("$name", name));
        create.Transaction = transaction;
        create.ExecuteNonQuery();
        return id;
    }
}
