using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

internal sealed record ParticipantRemoval(long Id, string Name, int? Chip, long ReadoutCount, bool HasStart);

internal sealed record ParticipantListRemoval(IReadOnlyList<ParticipantListRemoval.Entry> Entries)
{
    internal sealed record Entry(long Id, string FamilyName, string GivenName, long ClassId, int? Chip, bool Archived);

    internal int Count => Entries.Count;
    internal int ArchivedCount => Entries.Count(entry => entry.Archived);
}

public sealed partial class EventStore
{
    private static void InitializeParticipantArchive(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var column = Command(connection, "SELECT COUNT(*) FROM pragma_table_info('participants') WHERE name = 'is_archived'");
        column.Transaction = transaction;
        if (column.ExecuteScalar() is not 0L)
            return;

        using var migrate = Command(connection, """
            ALTER TABLE participants ADD COLUMN is_archived INTEGER NOT NULL DEFAULT 0 CHECK(is_archived IN (0, 1));
            ALTER TABLE participants ADD COLUMN archived_chip INTEGER CHECK(archived_chip > 0);
            """);
        migrate.Transaction = transaction;
        migrate.ExecuteNonQuery();
    }

    internal ParticipantRemoval GetParticipantRemoval(long eventId, long participantId)
    {
        using var connection = Open();
        return ReadParticipantRemoval(connection, null, eventId, participantId);
    }

    internal void RemoveParticipant(long eventId, ParticipantRemoval expected)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        if (ReadParticipantRemoval(connection, transaction, eventId, expected.Id) != expected)
            throw new RegistrationException("Дані учасника змінилися. Відкрийте видалення ще раз.");

        var sql = expected.ReadoutCount == 0
            ? "DELETE FROM participants WHERE competition_id = $event AND id = $id"
            : "UPDATE participants SET is_archived = 1, archived_chip = chip, chip = NULL WHERE competition_id = $event AND id = $id";
        using var remove = Command(connection, sql, ("$event", eventId), ("$id", expected.Id));
        remove.Transaction = transaction;
        remove.ExecuteNonQuery();
        transaction.Commit();
        NotifyResultsChanged(eventId);
    }

    internal ParticipantListRemoval GetParticipantListRemoval(long eventId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadParticipantListRemoval(connection, transaction, eventId);
    }

    internal void RemoveAllParticipants(long eventId, ParticipantListRemoval expected)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var current = ReadParticipantListRemoval(connection, transaction, eventId);
        if (!current.Entries.SequenceEqual(expected.Entries))
            throw new RegistrationException("Список учасників змінився. Відкрийте підтвердження видалення ще раз.");

        // Team membership and per-stage start times cascade from their respective parent rows.
        using var delete = Command(connection, """
            DELETE FROM rogaine_teams WHERE competition_id = $event;
            DELETE FROM relay_teams WHERE competition_id = $event;
            UPDATE team_rogaine_settings SET start_second = NULL WHERE competition_id = $event;
            UPDATE relay_groups SET start_second = NULL WHERE competition_id = $event;
            DELETE FROM participants WHERE competition_id = $event;
            """, ("$event", eventId));
        delete.Transaction = transaction;
        delete.ExecuteNonQuery();
        transaction.Commit();
        NotifyResultsChanged(eventId);
    }

    private static ParticipantListRemoval ReadParticipantListRemoval(SqliteConnection connection, SqliteTransaction transaction,
        long eventId)
    {
        using var journal = Command(connection, """
            SELECT EXISTS(SELECT 1 FROM card_readouts WHERE competition_id = $event)
            FROM competitions WHERE id = $event AND is_trashed = 0
            """, ("$event", eventId));
        journal.Transaction = transaction;
        var hasReadouts = (long?)journal.ExecuteScalar() ?? throw new RegistrationException("Змагання вже недоступне.");
        if (hasReadouts != 0)
            throw new RegistrationException("Потрібен порожній журнал на всіх етапах. Зчитки, позначені видаленими, також враховуються.");

        using var participants = Command(connection, """
            SELECT id, family_name, given_name, class_id, COALESCE(chip, archived_chip), is_archived
            FROM participants WHERE competition_id = $event ORDER BY id
            """, ("$event", eventId));
        participants.Transaction = transaction;
        using var rows = participants.ExecuteReader();
        var entries = new List<ParticipantListRemoval.Entry>();
        while (rows.Read())
            entries.Add(new ParticipantListRemoval.Entry(rows.GetInt64(0), rows.GetString(1), rows.GetString(2), rows.GetInt64(3),
                rows.IsDBNull(4) ? null : rows.GetInt32(4), rows.GetBoolean(5)));
        if (entries.Count == 0)
            throw new RegistrationException("У змаганні немає учасників для видалення.");
        return new ParticipantListRemoval(entries);
    }

    internal void RestoreParticipant(long eventId, long participantId, string? chipText)
    {
        var chip = ParseChip(chipText);
        if (chip is null && !string.IsNullOrWhiteSpace(chipText))
            throw new RegistrationException("Вкажіть цілий додатний номер чипа або залиште поле порожнім.");

        using var connection = Open();
        using var command = Command(connection, """
            UPDATE participants SET is_archived = 0, archived_chip = NULL, chip = $chip
            WHERE competition_id = $event AND id = $id AND is_archived = 1
            """, ("$chip", chip), ("$event", eventId), ("$id", participantId));
        try
        {
            if (command.ExecuteNonQuery() != 1)
                throw new RegistrationException("Учасника вже немає в архіві.");
        }
        catch (SqliteException error) when (error.SqliteExtendedErrorCode == UniqueConstraint)
        {
            throw new RegistrationException($"Чип {chip} уже видано іншому учаснику. Вкажіть інший номер або очистьте поле.");
        }
        NotifyResultsChanged(eventId);
    }

    private static ParticipantRemoval ReadParticipantRemoval(SqliteConnection connection, SqliteTransaction? transaction,
        long eventId, long participantId)
    {
        using var membership = Command(connection, """
            SELECT t.name FROM rogaine_team_members m JOIN rogaine_teams t ON t.id = m.team_id
            WHERE m.competition_id = $event AND m.participant_id = $id
            """, ("$event", eventId), ("$id", participantId));
        membership.Transaction = transaction;
        if (membership.ExecuteScalar() is string team)
            throw new RegistrationException($"Спочатку вилучіть учасника зі складу команди «{team}».");

        using var command = Command(connection, """
            SELECT p.family_name || ' ' || p.given_name, p.chip,
                   (SELECT COUNT(*) FROM card_readouts r WHERE r.competition_id = $event AND r.participant_id = p.id),
                   EXISTS(SELECT 1 FROM participant_starts s WHERE s.participant_id = p.id)
            FROM participants p WHERE p.competition_id = $event AND p.id = $id AND p.is_archived = 0
            """, ("$event", eventId), ("$id", participantId));
        command.Transaction = transaction;
        using var row = command.ExecuteReader();
        if (!row.Read())
            throw new RegistrationException("Учасника вже немає в списку учасників.");
        return new ParticipantRemoval(participantId, row.GetString(0), row.IsDBNull(1) ? null : row.GetInt32(1),
            row.GetInt64(2), row.GetBoolean(3));
    }
}
