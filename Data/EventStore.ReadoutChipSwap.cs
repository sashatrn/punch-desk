using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

public sealed partial class EventStore
{
    internal void SwapReadoutChips(long eventId, CardReadout first, ParticipantRow other,
        IReadOnlyCollection<long> expectedOtherReadouts, long? secondReadoutId)
    {
        if (first.IsDeleted || first.ParticipantId is not long firstOwner || firstOwner == other.Id
            || ParseChip(other.Chip) is not int otherChip || first.Chip == otherChip)
            throw new RegistrationException("Для обміну виберіть зчитку й двох учасників із різними чипами.");

        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var stageId = GetStageId(connection, transaction, eventId);
        using var otherReadouts = Command(connection, """
            SELECT id FROM card_readouts
            WHERE competition_id = $event AND stage_id = $stage AND participant_id = $participant AND chip = $chip AND is_deleted = 0
            """, ("$event", eventId), ("$participant", other.Id), ("$chip", otherChip), ("$stage", stageId));
        otherReadouts.Transaction = transaction;
        var currentOtherReadouts = new HashSet<long>();
        using (var rows = otherReadouts.ExecuteReader())
        {
            while (rows.Read())
                currentOtherReadouts.Add(rows.GetInt64(0));
        }

        if (!currentOtherReadouts.SetEquals(expectedOtherReadouts)
            || (secondReadoutId is long selected && !currentOtherReadouts.Contains(selected)))
            throw new RegistrationException("Зчитки другого чипа змінилися. Відкрийте обмін ще раз.");

        // Free one number inside the transaction so the existing uniqueness rule allows the swap.
        using var release = Command(connection, """
            UPDATE participants SET chip = NULL WHERE competition_id = $event AND id = $participant AND chip = $chip
            """, ("$event", eventId), ("$participant", firstOwner), ("$chip", first.Chip));
        release.Transaction = transaction;
        if (release.ExecuteNonQuery() != 1)
            throw new RegistrationException("Власник першого чипа змінився. Відкрийте обмін ще раз.");

        AssignChip(connection, transaction, eventId, other.Id, otherChip, first.Chip);
        AssignChip(connection, transaction, eventId, firstOwner, null, otherChip);
        MoveReadout(connection, transaction, eventId, stageId, first.Id, first.Chip, firstOwner, other.Id);
        if (secondReadoutId is long second)
            MoveReadout(connection, transaction, eventId, stageId, second, otherChip, other.Id, firstOwner);

        transaction.Commit();
        NotifyResultsChanged(eventId);
    }

    private static void MoveReadout(SqliteConnection connection, SqliteTransaction transaction,
        long eventId, long stageId, long readoutId, int chip, long from, long to)
    {
        using var command = Command(connection, """
            UPDATE card_readouts SET participant_id = $to
            WHERE competition_id = $event AND stage_id = $stage AND id = $readout AND chip = $chip AND participant_id = $from AND is_deleted = 0
            """, ("$event", eventId), ("$readout", readoutId), ("$chip", chip), ("$from", from), ("$to", to), ("$stage", stageId));
        command.Transaction = transaction;
        if (command.ExecuteNonQuery() != 1)
            throw new RegistrationException("Вибрана зчитка змінилася. Відкрийте обмін ще раз.");
    }
}
