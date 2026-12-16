using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

public sealed partial class EventStore
{
    internal void AssignScannedChip(long eventId, long participantId, int? previousChip, int chip)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        AssignChip(connection, transaction, eventId, participantId, previousChip, chip);
        transaction.Commit();
        NotifyResultsChanged(eventId);
    }

    private static void AssignChip(SqliteConnection connection, SqliteTransaction transaction,
        long eventId, long participantId, int? previousChip, int chip)
    {
        using var owner = Command(connection, """
            SELECT family_name || ' ' || given_name FROM participants
            WHERE competition_id = $event AND chip = $chip AND id <> $participant
            """, ("$event", eventId), ("$chip", chip), ("$participant", participantId));
        owner.Transaction = transaction;
        if (owner.ExecuteScalar() is string name)
            throw new RegistrationException($"Чип {chip} уже прив’язано до учасника «{name}».");

        using var update = Command(connection, """
            UPDATE participants SET chip = $chip
            WHERE competition_id = $event AND id = $participant AND chip IS $previous
            """, ("$event", eventId), ("$participant", participantId), ("$chip", chip), ("$previous", previousChip));
        update.Transaction = transaction;
        if (update.ExecuteNonQuery() != 1)
            throw new RegistrationException("Дані учасника змінилися. Виберіть його знову.");
    }
}
