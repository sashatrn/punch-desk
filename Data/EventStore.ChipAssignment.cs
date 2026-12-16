using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

public sealed partial class EventStore
{
    internal void AssignScannedChip(long eventId, long participantId, int? previousChip, int chip,
        long? confirmedOwnerId = null)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        AssignChip(connection, transaction, eventId, participantId, previousChip, chip, confirmedOwnerId);
        transaction.Commit();
        NotifyResultsChanged(eventId);
    }

    internal bool HasLatestChipReadout(long eventId, long participantId, int chip)
    {
        using var connection = Open();
        return HasLatestChipReadout(connection, null, eventId, participantId, chip);
    }

    private static bool HasLatestChipReadout(SqliteConnection connection, SqliteTransaction? transaction,
        long eventId, long participantId, int chip)
    {
        // A former owner's older readout cannot authorize another handoff of the same chip.
        using var readout = Command(connection, """
            SELECT participant_id FROM card_readouts
            WHERE competition_id = $event AND chip = $chip AND participant_id IS NOT NULL
            ORDER BY id DESC LIMIT 1
            """, ("$event", eventId), ("$chip", chip));
        readout.Transaction = transaction;
        return readout.ExecuteScalar() is long ownerId && ownerId == participantId;
    }

    private static void AssignChip(SqliteConnection connection, SqliteTransaction transaction,
        long eventId, long participantId, int? previousChip, int chip, long? confirmedOwnerId = null)
    {
        using var owner = Command(connection, """
            SELECT id, family_name || ' ' || given_name FROM participants
            WHERE competition_id = $event AND chip = $chip AND id <> $participant
            """, ("$event", eventId), ("$chip", chip), ("$participant", participantId));
        owner.Transaction = transaction;
        (long Id, string Name)? currentOwner = null;
        using (var reader = owner.ExecuteReader())
        {
            if (reader.Read())
                currentOwner = (reader.GetInt64(0), reader.GetString(1));
        }

        if (confirmedOwnerId is long ownerId)
        {
            if (currentOwner is not { } source || source.Id != ownerId)
                throw new RegistrationException($"Власник чипа {chip} змінився. Зчитайте чип знову.");
            if (!HasLatestChipReadout(connection, transaction, eventId, ownerId, chip))
                throw new RegistrationException($"Спочатку збережіть зчитку чипа {chip} для «{source.Name}».");

            using var release = Command(connection, """
                UPDATE participants SET chip = NULL
                WHERE competition_id = $event AND id = $owner AND chip = $chip
                """, ("$event", eventId), ("$owner", ownerId), ("$chip", chip));
            release.Transaction = transaction;
            release.ExecuteNonQuery();
        }
        else if (currentOwner is { } duplicate)
        {
            throw new RegistrationException($"Чип {chip} уже прив’язано до учасника «{duplicate.Name}».");
        }

        using var update = Command(connection, """
            UPDATE participants SET chip = $chip
            WHERE competition_id = $event AND id = $participant AND chip IS $previous
            """, ("$event", eventId), ("$participant", participantId), ("$chip", chip), ("$previous", previousChip));
        update.Transaction = transaction;
        if (update.ExecuteNonQuery() != 1)
            throw new RegistrationException("Дані учасника змінилися. Виберіть його знову.");
    }
}
