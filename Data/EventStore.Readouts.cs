using System.Globalization;
using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

public sealed partial class EventStore
{
    private static void InitializeReadouts(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = Command(connection, """
            CREATE UNIQUE INDEX IF NOT EXISTS participants_competition_id ON participants(competition_id, id);
            CREATE TABLE IF NOT EXISTS card_readouts (
                id INTEGER PRIMARY KEY,
                competition_id INTEGER NOT NULL REFERENCES competitions(id),
                participant_id INTEGER,
                chip INTEGER NOT NULL CHECK(chip > 0),
                received_at TEXT NOT NULL,
                start_at TEXT,
                finish_at TEXT,
                FOREIGN KEY(competition_id, participant_id) REFERENCES participants(competition_id, id)
            );
            CREATE INDEX IF NOT EXISTS card_readouts_by_competition ON card_readouts(competition_id, received_at DESC, id DESC);
            CREATE INDEX IF NOT EXISTS card_readouts_by_participant ON card_readouts(competition_id, participant_id, received_at DESC, id DESC);
            CREATE TABLE IF NOT EXISTS card_punches (
                readout_id INTEGER NOT NULL REFERENCES card_readouts(id) ON DELETE CASCADE,
                position INTEGER NOT NULL CHECK(position > 0),
                code INTEGER NOT NULL CHECK(code > 0),
                punched_at TEXT,
                PRIMARY KEY(readout_id, position)
            );
            """);
        command.Transaction = transaction;
        command.ExecuteNonQuery();
    }

    public long AddReadout(long eventId, CardReadoutInput input)
    {
        var punches = input.Punches.ToArray();
        if (input.Chip <= 0 || punches.Any(punch => punch.Code <= 0))
            throw new RegistrationException("Номер чипа й коди КП мають бути додатними числами.");

        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var readout = Command(connection, """
            INSERT INTO card_readouts(competition_id, participant_id, chip, received_at, start_at, finish_at)
            VALUES ($event, (SELECT id FROM participants WHERE competition_id = $event AND chip = $chip),
                    $chip, $received, $start, $finish)
            RETURNING id
            """, ("$event", eventId), ("$chip", input.Chip), ("$received", WriteTimestamp(input.ReceivedAt.ToUniversalTime())),
            ("$start", WriteTimestamp(input.Start)), ("$finish", WriteTimestamp(input.Finish)));
        readout.Transaction = transaction;
        var readoutId = (long)readout.ExecuteScalar()!;

        using var insertPunch = Command(connection, """
            INSERT INTO card_punches(readout_id, position, code, punched_at) VALUES ($readout, $position, $code, $time)
            """, ("$readout", readoutId));
        insertPunch.Transaction = transaction;
        var position = insertPunch.Parameters.Add("$position", SqliteType.Integer);
        var code = insertPunch.Parameters.Add("$code", SqliteType.Integer);
        var time = insertPunch.Parameters.Add("$time", SqliteType.Text);
        for (var index = 0; index < punches.Length; index++)
        {
            position.Value = index + 1;
            code.Value = punches[index].Code;
            time.Value = (object?)WriteTimestamp(punches[index].Time) ?? DBNull.Value;
            insertPunch.ExecuteNonQuery();
        }

        transaction.Commit();
        return readoutId;
    }

    public IReadOnlyList<CardReadout> GetReadouts(long eventId, long? participantId = null)
    {
        var participantFilter = participantId.HasValue ? " AND r.participant_id = $participant" : "";
        return Read($"""
            SELECT r.id, r.chip, r.received_at, r.start_at, r.finish_at, r.participant_id,
                   p.family_name || ' ' || p.given_name, g.name, g.course_id,
                   (SELECT COUNT(*) FROM card_punches WHERE readout_id = r.id)
            FROM card_readouts r
            LEFT JOIN participants p ON p.id = r.participant_id AND p.competition_id = r.competition_id
            LEFT JOIN race_classes g ON g.id = p.class_id AND g.competition_id = r.competition_id
            WHERE r.competition_id = $event{participantFilter}
            ORDER BY r.received_at DESC, r.id DESC
            """, row => new CardReadout(row.GetInt64(0), row.GetInt32(1), ReadTimestamp(row, 2)!.Value,
                ReadTimestamp(row, 3), ReadTimestamp(row, 4), row.IsDBNull(5) ? null : row.GetInt64(5),
                row.IsDBNull(6) ? null : row.GetString(6), row.IsDBNull(7) ? null : row.GetString(7),
                row.IsDBNull(8) ? null : row.GetInt64(8), row.GetInt32(9)),
            ("$event", eventId), ("$participant", participantId));
    }

    public IReadOnlyList<CardPunch> GetReadoutPunches(long eventId, long readoutId) => Read("""
        SELECT p.code, p.punched_at
        FROM card_punches p JOIN card_readouts r ON r.id = p.readout_id
        WHERE r.competition_id = $event AND r.id = $readout
        ORDER BY p.position
        """, row => new CardPunch(row.GetInt32(0), ReadTimestamp(row, 1)), ("$event", eventId), ("$readout", readoutId));

    public void LinkReadout(long eventId, long readoutId, long participantId)
    {
        using var connection = Open();
        using var command = Command(connection, """
            UPDATE card_readouts SET participant_id = $participant
            WHERE competition_id = $event AND id = $readout AND participant_id IS NULL
                AND EXISTS (SELECT 1 FROM participants
                    WHERE competition_id = $event AND id = $participant AND chip = card_readouts.chip)
            """, ("$event", eventId), ("$readout", readoutId), ("$participant", participantId));
        if (command.ExecuteNonQuery() != 1)
            throw new RegistrationException("Не вдалося прив’язати зчитування. Перевірте, кому в цьому змаганні призначено чип.");
    }

    private static string? WriteTimestamp(DateTimeOffset? value) => value?.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset? ReadTimestamp(SqliteDataReader row, int index) => row.IsDBNull(index)
        ? null : DateTimeOffset.ParseExact(row.GetString(index), "O", CultureInfo.InvariantCulture);
}
