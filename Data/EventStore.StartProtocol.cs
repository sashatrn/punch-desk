using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

public sealed partial class EventStore
{
    internal StartProtocol GetStartProtocol(long eventId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadStartProtocol(connection, transaction, eventId);
    }

    internal void SaveStartProtocol(StartProtocol expected, HashSet<long> groupIds, IReadOnlyList<StartAssignment> assignments,
        int parallelLimit)
    {
        if (assignments.Count == 0 || parallelLimit <= 0 || assignments.Any(assignment => assignment.Time.Ticks % TimeSpan.TicksPerSecond != 0))
            throw new RegistrationException("Перевірте стартові часи й ліміт одночасних стартів.");

        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var current = ReadStartProtocol(connection, transaction, expected.EventId);
        var selected = Selected(current);
        if (current.ParallelLimit != expected.ParallelLimit || !selected.SequenceEqual(Selected(expected)))
            throw new RegistrationException("Дані вибраних груп або ліміт старту змінилися. Відкрийте жеребкування знову.");
        var participantIds = assignments.Select(assignment => assignment.ParticipantId).ToHashSet();
        if (participantIds.Count != assignments.Count || !participantIds.SetEquals(selected.Select(entry => entry.ParticipantId)))
            throw new RegistrationException("Стартовий протокол має містити по одному часу для кожного учасника вибраних груп.");

        var conflicts = StartDraw.FindConflicts(current, assignments, parallelLimit);
        if (conflicts.Count > 0)
            throw new RegistrationException(conflicts[0]);

        using var save = Command(connection, """
            INSERT INTO participant_starts(participant_id, start_second) VALUES ($participant, $second)
            ON CONFLICT(participant_id) DO UPDATE SET start_second = excluded.start_second
            """);
        save.Transaction = transaction;
        var id = save.Parameters.Add("$participant", SqliteType.Integer);
        var second = save.Parameters.Add("$second", SqliteType.Integer);
        foreach (var assignment in assignments)
        {
            id.Value = assignment.ParticipantId;
            second.Value = StartDraw.Seconds(assignment.Time);
            save.ExecuteNonQuery();
        }

        using var preferences = Command(connection, """
            INSERT INTO start_protocol_preferences(competition_id, parallel_limit) VALUES ($event, $limit)
            ON CONFLICT(competition_id) DO UPDATE SET parallel_limit = excluded.parallel_limit
            """, ("$event", current.EventId), ("$limit", parallelLimit));
        preferences.Transaction = transaction;
        preferences.ExecuteNonQuery();
        transaction.Commit();

        StartProtocolEntry[] Selected(StartProtocol protocol) => protocol.Entries
            .Where(entry => groupIds.Contains(entry.GroupId)).OrderBy(entry => entry.ParticipantId).ToArray();
    }

    private static StartProtocol ReadStartProtocol(SqliteConnection connection, SqliteTransaction transaction, long eventId)
    {
        using var preferences = Command(connection,
            "SELECT parallel_limit FROM start_protocol_preferences WHERE competition_id = $event", ("$event", eventId));
        preferences.Transaction = transaction;
        var parallelLimit = preferences.ExecuteScalar() is long value ? (int)value : 2;

        using var command = Command(connection, """
            SELECT p.id, g.id, g.name, g.course_id, first.point_id, kp.station_code,
                   p.family_name || ' ' || p.given_name, p.club, draw.start_second
            FROM participants p
            JOIN race_classes g ON g.id = p.class_id AND g.competition_id = p.competition_id
            LEFT JOIN course_points first ON first.course_id = g.course_id AND first.position = 0
            LEFT JOIN control_points kp ON kp.id = first.point_id
            LEFT JOIN participant_starts draw ON draw.participant_id = p.id
            WHERE p.competition_id = $event
            ORDER BY g.name, p.family_name, p.given_name, p.id
            """, ("$event", eventId));
        command.Transaction = transaction;
        using var rows = command.ExecuteReader();
        var entries = new List<StartProtocolEntry>();
        while (rows.Read())
            entries.Add(new StartProtocolEntry(rows.GetInt64(0), rows.GetInt64(1), rows.GetString(2), rows.GetInt64(3),
                rows.IsDBNull(4) ? null : rows.GetInt64(4), rows.IsDBNull(5) ? null : rows.GetInt32(5), rows.GetString(6), rows.GetString(7),
                rows.IsDBNull(8) ? null : StartDraw.Time(rows.GetInt32(8))));
        return new StartProtocol(eventId, parallelLimit, entries);
    }
}
