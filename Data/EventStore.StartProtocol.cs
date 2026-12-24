using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

public sealed partial class EventStore
{
    private static void InitializeParticipantStartNumber(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var column = Command(connection, "SELECT COUNT(*) FROM pragma_table_info('participants') WHERE name = 'start_number'");
        column.Transaction = transaction;
        if (column.ExecuteScalar() is not 0L)
            return;

        using var migration = Command(connection, "ALTER TABLE participants ADD COLUMN start_number INTEGER CHECK(start_number > 0)");
        migration.Transaction = transaction;
        migration.ExecuteNonQuery();
    }

    private static void InitializeStartProtocolPreferences(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var column = Command(connection,
            "SELECT COUNT(*) FROM pragma_table_info('start_protocol_preferences') WHERE name = 'separate_shared_first_control'");
        column.Transaction = transaction;
        if (column.ExecuteScalar() is 0L)
        {
            using var migrate = Command(connection, """
                ALTER TABLE start_protocol_preferences ADD COLUMN separate_shared_first_control
                INTEGER NOT NULL DEFAULT 1 CHECK(separate_shared_first_control IN (0, 1))
                """);
            migrate.Transaction = transaction;
            migrate.ExecuteNonQuery();
        }
    }

    internal StartProtocol GetStartProtocol(long eventId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadStartProtocol(connection, transaction, eventId);
    }

    internal void SetParticipantStart(long eventId, StartProtocolEntry expected, TimeOnly time)
    {
        if (time.Ticks % TimeSpan.TicksPerSecond != 0)
            throw new RegistrationException("Вкажіть стартовий час із точністю до секунди.");

        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var current = ReadStartProtocol(connection, transaction, eventId);
        if (current.Entries.FirstOrDefault(entry => entry.ParticipantId == expected.ParticipantId) != expected)
            throw new RegistrationException("Дані учасника змінилися. Відкрийте стартовий протокол знову.");

        var stageId = GetStageId(connection, transaction, eventId);
        WriteParticipantStarts(connection, transaction, stageId, [new(expected.ParticipantId, time)]);
        transaction.Commit();
    }

    internal void SaveStartProtocol(StartProtocol expected, HashSet<long> groupIds, IReadOnlyList<StartAssignment> assignments,
        int parallelLimit, bool separateSharedFirstControl = true, int? minimumGroupIntervalSeconds = null,
        IReadOnlyList<long>? groupPriority = null)
    {
        if (assignments.Count == 0 || parallelLimit <= 0 || minimumGroupIntervalSeconds is <= 0 or >= StartDraw.SecondsPerDay ||
            assignments.Any(assignment => assignment.Time.Ticks % TimeSpan.TicksPerSecond != 0))
            throw new RegistrationException("Перевірте стартові часи й параметри старту.");

        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var current = ReadStartProtocol(connection, transaction, expected.EventId);
        var selected = Selected(current);
        if (current.ParallelLimit != expected.ParallelLimit ||
            current.SeparateSharedFirstControl != expected.SeparateSharedFirstControl ||
            (groupPriority is not null && !current.GroupPriority.SequenceEqual(expected.GroupPriority)) ||
            groupIds.Any(id => current.GroupMinimumIntervals.GetValueOrDefault(id) != expected.GroupMinimumIntervals.GetValueOrDefault(id)) ||
            !selected.SequenceEqual(Selected(expected)))
            throw new RegistrationException("Дані вибраних груп або налаштування старту змінилися. Відкрийте жеребкування знову.");
        var participantIds = assignments.Select(assignment => assignment.ParticipantId).ToHashSet();
        if (participantIds.Count != assignments.Count || !participantIds.SetEquals(selected.Select(entry => entry.ParticipantId)))
            throw new RegistrationException("Стартовий протокол має містити по одному часу для кожного учасника вибраних груп.");

        var stageId = GetStageId(connection, transaction, current.EventId);
        WriteParticipantStarts(connection, transaction, stageId, assignments);
        SaveStartGroupMinimumIntervals(connection, transaction, current.EventId, stageId, groupIds, minimumGroupIntervalSeconds);
        using var preferences = Command(connection, """
            INSERT INTO start_protocol_preferences(competition_id, parallel_limit, separate_shared_first_control, stage_id)
            VALUES ($event, $limit, $separate, $stage)
            ON CONFLICT(stage_id) DO UPDATE SET parallel_limit = excluded.parallel_limit,
                separate_shared_first_control = excluded.separate_shared_first_control
            """, ("$event", current.EventId), ("$limit", parallelLimit), ("$separate", separateSharedFirstControl ? 1 : 0), ("$stage", stageId));
        preferences.Transaction = transaction;
        preferences.ExecuteNonQuery();
        if (groupPriority is not null && !groupPriority.SequenceEqual(current.GroupPriority))
            SaveStartGroupPriority(connection, transaction, current.EventId, stageId, groupPriority);
        transaction.Commit();

        StartProtocolEntry[] Selected(StartProtocol protocol) => protocol.Entries
            .Where(entry => groupIds.Contains(entry.GroupId)).OrderBy(entry => entry.ParticipantId).ToArray();
    }

    private static void SaveStartGroupMinimumIntervals(SqliteConnection connection, SqliteTransaction transaction, long eventId,
        long stageId, HashSet<long> groupIds, int? minimumSeconds)
    {
        using var save = Command(connection, minimumSeconds.HasValue ? """
            INSERT INTO start_group_minimum_intervals(competition_id, class_id, minimum_seconds, stage_id) VALUES ($event, $class, $minimum, $stage)
            ON CONFLICT(stage_id, class_id) DO UPDATE SET minimum_seconds = excluded.minimum_seconds
            """ : "DELETE FROM start_group_minimum_intervals WHERE competition_id = $event AND stage_id = $stage AND class_id = $class", ("$event", eventId), ("$stage", stageId));
        save.Transaction = transaction;
        if (minimumSeconds is { } minimum)
            save.Parameters.AddWithValue("$minimum", minimum);
        var classId = save.Parameters.Add("$class", SqliteType.Integer);
        foreach (var groupId in groupIds)
        {
            classId.Value = groupId;
            save.ExecuteNonQuery();
        }
    }

    private static void WriteParticipantStarts(SqliteConnection connection, SqliteTransaction transaction, long stageId,
        IReadOnlyList<StartAssignment> assignments)
    {
        using var save = Command(connection, """
            INSERT INTO participant_starts(participant_id, start_second, stage_id) VALUES ($participant, $second, $stage)
            ON CONFLICT(stage_id, participant_id) DO UPDATE SET start_second = excluded.start_second
            """, ("$stage", stageId));
        save.Transaction = transaction;
        var id = save.Parameters.Add("$participant", SqliteType.Integer);
        var second = save.Parameters.Add("$second", SqliteType.Integer);
        foreach (var assignment in assignments)
        {
            id.Value = assignment.ParticipantId;
            second.Value = StartDraw.Seconds(assignment.Time);
            save.ExecuteNonQuery();
        }
    }

    private static void SaveStartGroupPriority(SqliteConnection connection, SqliteTransaction transaction, long eventId, long stageId,
        IReadOnlyList<long> groupPriority)
    {
        using var clear = Command(connection, "DELETE FROM start_group_priorities WHERE competition_id = $event AND stage_id = $stage", ("$event", eventId), ("$stage", stageId));
        clear.Transaction = transaction;
        clear.ExecuteNonQuery();

        using var insert = Command(connection, """
            INSERT INTO start_group_priorities(competition_id, class_id, position, stage_id) VALUES ($event, $class, $position, $stage)
            """, ("$event", eventId), ("$stage", stageId));
        insert.Transaction = transaction;
        var classId = insert.Parameters.Add("$class", SqliteType.Integer);
        var position = insert.Parameters.Add("$position", SqliteType.Integer);
        for (var index = 0; index < groupPriority.Count; index++)
        {
            classId.Value = groupPriority[index];
            position.Value = index;
            insert.ExecuteNonQuery();
        }
    }

    private StartProtocol ReadStartProtocol(SqliteConnection connection, SqliteTransaction transaction, long eventId)
    {
        var stageId = GetStageId(connection, transaction, eventId);
        var parallelLimit = 2;
        var separateSharedFirstControl = true;
        using (var preferences = Command(connection, """
            SELECT parallel_limit, separate_shared_first_control FROM start_protocol_preferences WHERE competition_id = $event AND stage_id = $stage
            """, ("$event", eventId), ("$stage", stageId)))
        {
            preferences.Transaction = transaction;
            using var settings = preferences.ExecuteReader();
            if (settings.Read())
            {
                parallelLimit = settings.GetInt32(0);
                separateSharedFirstControl = settings.GetBoolean(1);
            }
        }

        var groupPriority = new List<long>();
        using (var priority = Command(connection,
            "SELECT class_id FROM start_group_priorities WHERE competition_id = $event AND stage_id = $stage ORDER BY position", ("$event", eventId), ("$stage", stageId)))
        {
            priority.Transaction = transaction;
            using var ranks = priority.ExecuteReader();
            while (ranks.Read())
                groupPriority.Add(ranks.GetInt64(0));
        }

        var groupMinimumIntervals = new Dictionary<long, int>();
        using (var intervals = Command(connection,
            "SELECT class_id, minimum_seconds FROM start_group_minimum_intervals WHERE competition_id = $event AND stage_id = $stage", ("$event", eventId), ("$stage", stageId)))
        {
            intervals.Transaction = transaction;
            using var rules = intervals.ExecuteReader();
            while (rules.Read())
                groupMinimumIntervals.Add(rules.GetInt64(0), rules.GetInt32(1));
        }

        using var command = Command(connection, """
            SELECT p.id, g.id, g.name, c.id, first.point_id, kp.station_code,
                   p.family_name, p.given_name, COALESCE(club.name, ''), draw.start_second, c.name, p.chip, c.length_meters,
                   p.start_number
            FROM participants p
            LEFT JOIN clubs club ON club.id = p.club_id
            JOIN race_classes g ON g.id = p.class_id AND g.competition_id = p.competition_id
            JOIN stage_group_courses sc ON sc.class_id = g.id AND sc.stage_id = $stage
            JOIN courses c ON c.id = sc.course_id AND c.competition_id = g.competition_id
            LEFT JOIN course_points first ON first.course_id = c.id AND first.position = 0
            LEFT JOIN control_points kp ON kp.id = first.point_id
            LEFT JOIN participant_starts draw ON draw.participant_id = p.id AND draw.stage_id = $stage
            WHERE p.competition_id = $event AND p.is_archived = 0
                AND NOT EXISTS (SELECT 1 FROM stage_participant_exclusions e WHERE e.stage_id = $stage AND e.participant_id = p.id)
            ORDER BY g.name, p.family_name, p.given_name, p.id
            """, ("$event", eventId), ("$stage", stageId));
        command.Transaction = transaction;
        using var rows = command.ExecuteReader();
        var entries = new List<StartProtocolEntry>();
        while (rows.Read())
            entries.Add(new StartProtocolEntry(rows.GetInt64(0), rows.GetInt64(1), rows.GetString(2), rows.GetInt64(3),
                rows.IsDBNull(4) ? null : rows.GetInt64(4), rows.IsDBNull(5) ? null : rows.GetInt32(5),
                rows.GetString(6), rows.GetString(7), rows.GetString(8), rows.IsDBNull(9) ? null : StartDraw.Time(rows.GetInt32(9)))
            {
                CourseName = rows.GetString(10),
                Chip = rows.IsDBNull(11) ? null : rows.GetInt32(11),
                CourseLengthMeters = rows.IsDBNull(12) ? null : rows.GetDouble(12),
                StartNumber = rows.IsDBNull(13) ? null : rows.GetInt32(13)
            });
        return new StartProtocol(eventId, parallelLimit, separateSharedFirstControl, groupPriority, groupMinimumIntervals, entries);
    }
}
