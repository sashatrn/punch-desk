using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

public sealed partial class EventStore
{
    private static void InitializeRogaine(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = Command(connection, """
            CREATE TABLE IF NOT EXISTS rogaine_rules (
                competition_id INTEGER PRIMARY KEY REFERENCES competitions(id) ON DELETE CASCADE,
                limit_minutes INTEGER NOT NULL CHECK(limit_minutes BETWEEN 1 AND 10080),
                penalty_per_minute INTEGER NOT NULL CHECK(penalty_per_minute BETWEEN 0 AND 100000),
                max_overtime_minutes INTEGER CHECK(max_overtime_minutes BETWEEN 0 AND 10080)
            );
            CREATE TABLE IF NOT EXISTS rogaine_control_scores (
                competition_id INTEGER NOT NULL REFERENCES rogaine_rules(competition_id) ON DELETE CASCADE,
                station_code INTEGER NOT NULL CHECK(station_code > 0),
                points INTEGER NOT NULL CHECK(points BETWEEN 0 AND 100000),
                PRIMARY KEY (competition_id, station_code)
            );
            """);
        command.Transaction = transaction;
        command.ExecuteNonQuery();

        using var column = Command(connection, "SELECT COUNT(*) FROM pragma_table_info('rogaine_rules') WHERE name = 'max_overtime_minutes'");
        column.Transaction = transaction;
        if (column.ExecuteScalar() is 0L)
        {
            using var migrate = Command(connection, """
                ALTER TABLE rogaine_rules ADD COLUMN max_overtime_minutes INTEGER CHECK(max_overtime_minutes BETWEEN 0 AND 10080)
                """);
            migrate.Transaction = transaction;
            migrate.ExecuteNonQuery();
        }

        using var courseColumn = Command(connection, "SELECT COUNT(*) FROM pragma_table_info('courses') WHERE name = 'rogaine_limit_minutes'");
        courseColumn.Transaction = transaction;
        if (courseColumn.ExecuteScalar() is 0L)
        {
            using var migrate = Command(connection, """
                ALTER TABLE courses ADD COLUMN rogaine_limit_minutes INTEGER CHECK(rogaine_limit_minutes BETWEEN 1 AND 10080);
                DROP VIEW IF EXISTS course_sequences;
                """);
            migrate.Transaction = transaction;
            migrate.ExecuteNonQuery();
        }
    }

    private static void InsertRogaineRules(SqliteConnection connection, SqliteTransaction transaction, long eventId)
    {
        var defaults = new RogaineRules();
        using var command = Command(connection, """
            INSERT INTO rogaine_rules(competition_id, limit_minutes, penalty_per_minute, max_overtime_minutes)
            VALUES ($event, $limit, $penalty, $maximum)
            """, ("$event", eventId), ("$limit", defaults.LimitMinutes), ("$penalty", defaults.PenaltyPerMinute),
            ("$maximum", defaults.MaxOvertimeMinutes));
        command.Transaction = transaction;
        command.ExecuteNonQuery();
    }

    internal IReadOnlyDictionary<int, int> GetRogainePoints(long eventId)
    {
        using var connection = Open();
        return ReadRogainePoints(connection, null, eventId);
    }

    private static Dictionary<int, int> ReadRogainePoints(SqliteConnection connection, SqliteTransaction? transaction, long eventId)
    {
        using var command = Command(connection, """
            SELECT DISTINCT p.station_code, COALESCE(s.points, $default)
            FROM control_points p LEFT JOIN rogaine_control_scores s
                ON s.competition_id = p.competition_id AND s.station_code = p.station_code
            WHERE p.competition_id = $event AND p.kind = 'Control' AND p.station_code IS NOT NULL
            ORDER BY p.station_code
            """, ("$event", eventId), ("$default", RogaineRules.DefaultControlPoints));
        command.Transaction = transaction;
        using var rows = command.ExecuteReader();
        var points = new Dictionary<int, int>();
        while (rows.Read())
            points.Add(rows.GetInt32(0), rows.GetInt32(1));
        return points;
    }

    internal void SetRogaineSettings(long eventId, RogaineSettings settings)
    {
        var rules = settings.Rules;
        if (rules.LimitMinutes is < 1 or > RogaineRules.MaxLimitMinutes ||
            rules.MaxOvertimeMinutes is < 0 or > RogaineRules.MaxLimitMinutes ||
            rules.PenaltyPerMinute is < 0 or > RogaineRules.MaxPoints ||
            settings.PointsByCode.Values.Any(points => points is < 0 or > RogaineRules.MaxPoints))
            throw new RegistrationException("Перевірте ліміт часу, допустиме перевищення, штраф і бали за КП.");

        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var update = Command(connection, """
            UPDATE rogaine_rules SET limit_minutes = $limit, penalty_per_minute = $penalty, max_overtime_minutes = $maximum
            WHERE competition_id = $event AND EXISTS (SELECT 1 FROM competitions WHERE id = $event AND is_trashed = 0)
            """, ("$event", eventId), ("$limit", rules.LimitMinutes), ("$penalty", rules.PenaltyPerMinute),
            ("$maximum", rules.MaxOvertimeMinutes));
        update.Transaction = transaction;
        if (update.ExecuteNonQuery() != 1)
            throw new RegistrationException("Рогейн уже недоступний.");

        var current = ReadRogainePoints(connection, transaction, eventId);
        foreach (var (code, points) in settings.PointsByCode)
        {
            if (!current.ContainsKey(code))
                throw new RegistrationException($"КП {code} вже немає у змаганні.");

            using var save = Command(connection, """
                INSERT INTO rogaine_control_scores(competition_id, station_code, points) VALUES ($event, $code, $points)
                ON CONFLICT(competition_id, station_code) DO UPDATE SET points = excluded.points
                """, ("$event", eventId), ("$code", code), ("$points", points));
            save.Transaction = transaction;
            save.ExecuteNonQuery();
        }
        transaction.Commit();
        NotifyResultsChanged(eventId);
    }
}
