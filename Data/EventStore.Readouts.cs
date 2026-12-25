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
                chip_rented INTEGER NOT NULL DEFAULT 0 CHECK(chip_rented IN (0, 1)),
                is_deleted INTEGER NOT NULL DEFAULT 0 CHECK(is_deleted IN (0, 1)),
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
            CREATE TABLE IF NOT EXISTS simulated_readouts (
                readout_id INTEGER PRIMARY KEY REFERENCES card_readouts(id) ON DELETE CASCADE,
                run_id TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS simulated_readouts_by_run ON simulated_readouts(run_id);
            """);
        command.Transaction = transaction;
        command.ExecuteNonQuery();

        using var column = Command(connection, "SELECT COUNT(*) FROM pragma_table_info('card_readouts') WHERE name = 'is_deleted'");
        column.Transaction = transaction;
        if (column.ExecuteScalar() is 0L)
        {
            using var migrate = Command(connection, """
                ALTER TABLE card_readouts ADD COLUMN is_deleted INTEGER NOT NULL DEFAULT 0 CHECK(is_deleted IN (0, 1))
                """);
            migrate.Transaction = transaction;
            migrate.ExecuteNonQuery();
        }
    }

    public long AddReadout(long eventId, CardReadoutInput input) => RecordReadout(eventId, input).Id;

    internal (long Id, bool IsChipRented, long? ParticipantId) RecordReadout(long eventId, CardReadoutInput input)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var readout = InsertReadout(connection, transaction, eventId, input);
        transaction.Commit();
        NotifyResultsChanged(eventId);
        return readout;
    }

    public (Guid RunId, long ReadoutId) StartReadoutSimulation(long eventId, CardReadoutInput firstReadout,
        bool useUnregisteredChip = false)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var existing = Command(connection, """
            SELECT EXISTS(SELECT 1 FROM card_readouts WHERE competition_id = $event AND stage_id = $stage)
            """, ("$event", eventId), ("$stage", GetStageId(connection, transaction, eventId)));
        existing.Transaction = transaction;
        if (existing.ExecuteScalar() is 1L)
            throw new RegistrationException("Симуляцію можна запустити лише з порожнім журналом.");

        var runId = Guid.NewGuid();
        var readoutId = InsertSimulatedReadout(connection, transaction, eventId, runId, firstReadout, useUnregisteredChip);
        transaction.Commit();
        NotifyResultsChanged(eventId);
        return (runId, readoutId);
    }

    public long AddSimulatedReadout(long eventId, Guid runId, CardReadoutInput input, bool useUnregisteredChip = false)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        // Rollback removes the run's markers, so a queued write cannot restore its readouts.
        using var activeRun = Command(connection, """
            SELECT EXISTS(
                SELECT 1 FROM simulated_readouts s JOIN card_readouts r ON r.id = s.readout_id
                WHERE r.competition_id = $event AND r.stage_id = $stage AND s.run_id = $run
            )
            """, ("$event", eventId), ("$run", runId.ToString("D")), ("$stage", GetStageId(connection, transaction, eventId)));
        activeRun.Transaction = transaction;
        if (activeRun.ExecuteScalar() is 0L)
            throw new RegistrationException("Цей запуск симуляції вже відкочено або він належить іншому змаганню.");

        var readoutId = InsertSimulatedReadout(connection, transaction, eventId, runId, input, useUnregisteredChip);
        transaction.Commit();
        NotifyResultsChanged(eventId);
        return readoutId;
    }

    public int RollbackSimulatedReadouts(long eventId)
    {
        using var connection = Open();
        using var command = Command(connection, """
            DELETE FROM card_readouts
            WHERE competition_id = $event AND stage_id = $stage AND EXISTS (SELECT 1 FROM simulated_readouts WHERE readout_id = card_readouts.id)
                AND EXISTS (SELECT 1 FROM competitions WHERE id = $event AND is_trashed = 0)
            """, ("$event", eventId), ("$stage", GetStageId(connection, null, eventId)));
        var deleted = command.ExecuteNonQuery();
        if (deleted > 0)
            NotifyResultsChanged(eventId);
        return deleted;
    }

    internal (bool HasReadouts, bool HasSimulatedReadouts, bool HasCurrentRun) GetSimulationAvailability(
        long eventId, Guid? runId = null) => Read("""
            SELECT EXISTS(SELECT 1 FROM card_readouts WHERE competition_id = $event AND stage_id = $stage),
                   EXISTS(SELECT 1 FROM card_readouts r
                          JOIN simulated_readouts s ON s.readout_id = r.id WHERE r.competition_id = $event AND r.stage_id = $stage),
                   EXISTS(SELECT 1 FROM simulated_readouts s
                          JOIN card_readouts r ON r.id = s.readout_id WHERE s.run_id = $run AND r.competition_id = $event AND r.stage_id = $stage)
            """, row => (row.GetBoolean(0), row.GetBoolean(1), row.GetBoolean(2)),
            ("$event", eventId), ("$run", runId?.ToString("D")), StageParameter(eventId))[0];

    private long InsertSimulatedReadout(SqliteConnection connection, SqliteTransaction transaction,
        long eventId, Guid runId, CardReadoutInput input, bool useUnregisteredChip)
    {
        if (useUnregisteredChip)
            input = input with { Chip = FindUnregisteredChip(connection, transaction, eventId, input.Chip) };

        var readoutId = InsertReadout(connection, transaction, eventId, input).Id;
        using var command = Command(connection, "INSERT INTO simulated_readouts(readout_id, run_id) VALUES ($readout, $run)",
            ("$readout", readoutId), ("$run", runId.ToString("D")));
        command.Transaction = transaction;
        command.ExecuteNonQuery();
        return readoutId;
    }

    private static int FindUnregisteredChip(SqliteConnection connection, SqliteTransaction transaction, long eventId, int preferredChip)
    {
        using var command = Command(connection, """
            SELECT chip FROM participants WHERE chip >= $chip
            UNION
            SELECT chip FROM card_readouts WHERE competition_id = $event AND chip >= $chip
            ORDER BY chip
            """, ("$chip", preferredChip), ("$event", eventId));
        command.Transaction = transaction;
        using var reader = command.ExecuteReader();
        long chip = preferredChip;
        while (reader.Read() && reader.GetInt64(0) == chip)
            chip++;

        return chip is > 0 and <= int.MaxValue ? (int)chip
            : throw new RegistrationException("Не вдалося підібрати вільний номер для тестового чипа.");
    }

    private (long Id, bool IsChipRented, long? ParticipantId) InsertReadout(SqliteConnection connection, SqliteTransaction transaction,
        long eventId, CardReadoutInput input)
    {
        var punches = input.Punches.ToArray();
        if (input.Chip <= 0 || punches.Any(punch => punch.Code <= 0))
            throw new RegistrationException("Номер чипа й коди КП мають бути додатними числами.");

        var stageId = GetStageId(connection, transaction, eventId);
        using var readout = Command(connection, """
            INSERT INTO card_readouts(competition_id, participant_id, chip, received_at, start_at, finish_at, chip_rented, stage_id)
            SELECT $event, p.id, $chip, $received, $start, $finish, COALESCE(p.chip_rented, 0), $stage
            FROM (SELECT 1) LEFT JOIN participants p ON p.competition_id = $event AND p.chip = $chip
            WHERE EXISTS (SELECT 1 FROM competitions WHERE id = $event AND is_trashed = 0)
            RETURNING id, chip_rented, participant_id
            """, ("$event", eventId), ("$chip", input.Chip), ("$received", WriteTimestamp(input.ReceivedAt.ToUniversalTime())),
            ("$start", WriteTimestamp(input.Start)), ("$finish", WriteTimestamp(input.Finish)), ("$stage", stageId));
        readout.Transaction = transaction;
        long readoutId;
        bool rented;
        long? participantId;
        using (var row = readout.ExecuteReader())
        {
            if (!row.Read())
                throw new RegistrationException("Змагання вже немає серед доступних для зчитування.");
            readoutId = row.GetInt64(0);
            rented = row.GetBoolean(1);
            participantId = row.IsDBNull(2) ? null : row.GetInt64(2);
        }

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

        return (readoutId, rented, participantId);
    }

    public IReadOnlyList<CardReadout> GetReadouts(long eventId, long? participantId = null, bool includeDeleted = false) =>
        ReadReadouts(eventId, participantId, includeDeleted, readoutId: null);

    internal CardReadout? GetReadout(long eventId, long readoutId) =>
        ReadReadouts(eventId, participantId: null, includeDeleted: false, readoutId).SingleOrDefault();

    private IReadOnlyList<CardReadout> ReadReadouts(long eventId, long? participantId, bool includeDeleted, long? readoutId)
    {
        var filter = readoutId.HasValue ? " AND r.id = $readout"
            : participantId.HasValue ? " AND r.participant_id = $participant" : "";
        return Read($"""
            SELECT r.id, r.chip, r.received_at, r.start_at, r.finish_at, r.participant_id,
                   p.family_name || ' ' || p.given_name, g.name,
                   CASE WHEN relay.competition_id IS NULL THEN sc.course_id
                        WHEN EXISTS (SELECT 1 FROM relay_course_assignments a WHERE a.competition_id = rt.competition_id AND a.class_id = rt.class_id)
                        THEN ra.course_id ELSE rl.course_id END,
                   (SELECT COUNT(*) FROM card_punches WHERE readout_id = r.id), s.run_id, r.chip_rented, r.is_deleted
            FROM card_readouts r
            LEFT JOIN participants p ON p.id = r.participant_id AND p.competition_id = r.competition_id
            LEFT JOIN rogaine_team_members m ON m.participant_id = p.id AND m.competition_id = p.competition_id
            LEFT JOIN rogaine_teams t ON t.id = m.team_id AND t.competition_id = m.competition_id
            LEFT JOIN relay_competitions relay ON relay.competition_id = r.competition_id
            LEFT JOIN relay_members rm ON rm.participant_id = p.id AND rm.competition_id = p.competition_id
            LEFT JOIN relay_teams rt ON rt.id = rm.team_id AND rt.competition_id = rm.competition_id
            LEFT JOIN relay_legs rl ON rl.competition_id = rt.competition_id AND rl.class_id = rt.class_id AND rl.leg_number = rm.leg_number
            LEFT JOIN relay_course_assignments ra ON ra.competition_id = rt.competition_id AND ra.team_number = rt.team_number
                AND ra.class_id = rt.class_id AND ra.leg_number = rm.leg_number
            LEFT JOIN race_classes g ON g.id = COALESCE(t.class_id, rt.class_id, p.class_id) AND g.competition_id = r.competition_id
            LEFT JOIN stage_group_courses sc ON sc.class_id = g.id AND sc.stage_id = r.stage_id
            LEFT JOIN simulated_readouts s ON s.readout_id = r.id
            WHERE r.competition_id = $event AND r.stage_id = $stage{filter} AND ($includeDeleted OR r.is_deleted = 0)
            ORDER BY r.received_at DESC, r.id DESC
            """, row => new CardReadout(row.GetInt64(0), row.GetInt32(1), ReadTimestamp(row, 2)!.Value,
                ReadTimestamp(row, 3), ReadTimestamp(row, 4), row.IsDBNull(5) ? null : row.GetInt64(5),
                row.IsDBNull(6) ? null : row.GetString(6), row.IsDBNull(7) ? null : row.GetString(7),
                row.IsDBNull(8) ? null : row.GetInt64(8), row.GetInt32(9))
            {
                SimulationRunId = row.IsDBNull(10) ? null : Guid.ParseExact(row.GetString(10), "D"),
                IsChipRented = row.GetBoolean(11),
                IsDeleted = row.GetBoolean(12)
            },
            ("$event", eventId), ("$participant", participantId), ("$includeDeleted", includeDeleted), ("$readout", readoutId), StageParameter(eventId));
    }

    internal void SetReadoutDeleted(long eventId, long readoutId, bool deleted)
    {
        using var connection = Open();
        using var command = Command(connection, """
            UPDATE card_readouts SET is_deleted = $deleted
            WHERE competition_id = $event AND stage_id = $stage AND id = $readout AND is_deleted <> $deleted
            """, ("$event", eventId), ("$readout", readoutId), ("$deleted", deleted), ("$stage", GetStageId(connection, null, eventId)));
        if (command.ExecuteNonQuery() != 1)
            throw new RegistrationException("Стан зчитки вже змінився або запису немає в журналі.");
        NotifyResultsChanged(eventId);
    }

    internal void MoveReadoutToStage(long eventId, long readoutId, long destinationId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var sourceId = GetStageId(connection, transaction, eventId);
        using var move = Command(connection, """
            UPDATE card_readouts SET stage_id = $destination
            WHERE id = $readout AND competition_id = $event AND stage_id = $source AND is_deleted = 0
                AND NOT EXISTS (SELECT 1 FROM simulated_readouts WHERE readout_id = $readout)
                AND EXISTS (SELECT 1 FROM competitions WHERE id = $event AND is_trashed = 0)
                AND EXISTS (SELECT 1 FROM competition_stages WHERE id = $destination AND competition_id = $event AND id <> $source)
            """, ("$event", eventId), ("$readout", readoutId), ("$source", sourceId), ("$destination", destinationId));
        move.Transaction = transaction;
        if (move.ExecuteNonQuery() != 1)
            throw new RegistrationException("Не вдалося перенести зчитку. Перевірте її стан і виберіть інший етап цього змагання.");
        transaction.Commit();
        NotifyResultsChanged(eventId);
    }

    public IReadOnlyList<CardPunch> GetReadoutPunches(long eventId, long readoutId) => Read("""
        SELECT p.code, p.punched_at
        FROM card_punches p JOIN card_readouts r ON r.id = p.readout_id
        WHERE r.competition_id = $event AND r.stage_id = $stage AND r.id = $readout
        ORDER BY p.position
        """, row => new CardPunch(row.GetInt32(0), ReadTimestamp(row, 1)), ("$event", eventId), ("$readout", readoutId), StageParameter(eventId));

    public void LinkReadout(long eventId, long readoutId, long participantId)
    {
        using var connection = Open();
        LinkReadout(connection, null, eventId, readoutId, participantId);
        NotifyResultsChanged(eventId);
    }

    internal void AssignReadoutChip(long eventId, long readoutId, long participantId, int? previousChip)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var chip = GetUnlinkedReadoutChip(connection, transaction, eventId, readoutId);
        AssignChip(connection, transaction, eventId, participantId, previousChip, chip);
        LinkReadout(connection, transaction, eventId, readoutId, participantId);
        transaction.Commit();
        NotifyResultsChanged(eventId);
    }

    internal void AddParticipantForReadout(long eventId, long readoutId, ParticipantRow row)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var chip = GetUnlinkedReadoutChip(connection, transaction, eventId, readoutId);
        row.Chip = chip.ToString(CultureInfo.InvariantCulture);
        SaveParticipants(connection, transaction, eventId, [row], update: false);

        using var participant = Command(connection, "SELECT id FROM participants WHERE competition_id = $event AND chip = $chip",
            ("$event", eventId), ("$chip", chip));
        participant.Transaction = transaction;
        var participantId = (long)participant.ExecuteScalar()!;
        LinkReadout(connection, transaction, eventId, readoutId, participantId);
        transaction.Commit();
        NotifyResultsChanged(eventId);
    }

    private int GetUnlinkedReadoutChip(SqliteConnection connection, SqliteTransaction transaction,
        long eventId, long readoutId)
    {
        using var query = Command(connection, """
            SELECT chip FROM card_readouts
            WHERE competition_id = $event AND stage_id = $stage AND id = $readout AND participant_id IS NULL AND is_deleted = 0
            """, ("$event", eventId), ("$readout", readoutId), ("$stage", GetStageId(connection, transaction, eventId)));
        query.Transaction = transaction;
        return query.ExecuteScalar() is long chip ? (int)chip
            : throw new RegistrationException("Цю зчитку вже прив’язано, видалено або її немає в журналі.");
    }

    private void LinkReadout(SqliteConnection connection, SqliteTransaction? transaction,
        long eventId, long readoutId, long participantId)
    {
        using var command = Command(connection, """
            UPDATE card_readouts SET participant_id = $participant, chip_rented = (
                SELECT chip_rented FROM participants WHERE competition_id = $event AND id = $participant)
            WHERE competition_id = $event AND stage_id = $stage AND id = $readout AND participant_id IS NULL AND is_deleted = 0
                AND EXISTS (SELECT 1 FROM participants
                    WHERE competition_id = $event AND id = $participant AND chip = card_readouts.chip)
            """, ("$event", eventId), ("$readout", readoutId), ("$participant", participantId), ("$stage", GetStageId(connection, transaction, eventId)));
        command.Transaction = transaction;
        if (command.ExecuteNonQuery() != 1)
            throw new RegistrationException("Не вдалося прив’язати зчитування. Перевірте, кому в цьому змаганні призначено чип.");
    }

    private static string? WriteTimestamp(DateTimeOffset? value) => value?.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset? ReadTimestamp(SqliteDataReader row, int index) => row.IsDBNull(index)
        ? null : DateTimeOffset.ParseExact(row.GetString(index), "O", CultureInfo.InvariantCulture);
}
