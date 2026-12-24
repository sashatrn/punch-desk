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
                max_overtime_minutes INTEGER CHECK(max_overtime_minutes BETWEEN 0 AND 10080),
                max_team_control_interval_minutes INTEGER CHECK(max_team_control_interval_minutes BETWEEN 0 AND 2147483647)
            );
            CREATE TABLE IF NOT EXISTS rogaine_control_scores (
                competition_id INTEGER NOT NULL REFERENCES rogaine_rules(competition_id) ON DELETE CASCADE,
                station_code INTEGER NOT NULL CHECK(station_code > 0),
                points INTEGER NOT NULL CHECK(points BETWEEN 0 AND 2147483647),
                PRIMARY KEY (competition_id, station_code)
            );
            """);
        command.Transaction = transaction;
        command.ExecuteNonQuery();

        using var scoresSchema = Command(connection, "SELECT sql FROM sqlite_schema WHERE name = 'rogaine_control_scores'");
        scoresSchema.Transaction = transaction;
        if (scoresSchema.ExecuteScalar() is string sql && sql.Contains("points BETWEEN 0 AND 100000)", StringComparison.Ordinal))
        {
            using var migrate = Command(connection, """
                CREATE TABLE upgraded_rogaine_control_scores (
                    competition_id INTEGER NOT NULL REFERENCES rogaine_rules(competition_id) ON DELETE CASCADE,
                    station_code INTEGER NOT NULL CHECK(station_code > 0),
                    points INTEGER NOT NULL CHECK(points BETWEEN 0 AND 2147483647),
                    PRIMARY KEY (competition_id, station_code)
                );
                INSERT INTO upgraded_rogaine_control_scores SELECT competition_id, station_code, points FROM rogaine_control_scores;
                DROP TABLE rogaine_control_scores;
                ALTER TABLE upgraded_rogaine_control_scores RENAME TO rogaine_control_scores;
                """);
            migrate.Transaction = transaction;
            migrate.ExecuteNonQuery();
        }

        using var intervalColumn = Command(connection, """
            SELECT COUNT(*) FROM pragma_table_info('rogaine_rules') WHERE name = 'max_team_control_interval_minutes'
            """);
        intervalColumn.Transaction = transaction;
        if (intervalColumn.ExecuteScalar() is 0L)
        {
            using var migrate = Command(connection, """
                ALTER TABLE rogaine_rules ADD COLUMN max_team_control_interval_minutes INTEGER
                    CHECK(max_team_control_interval_minutes BETWEEN 0 AND 2147483647)
                """);
            migrate.Transaction = transaction;
            migrate.ExecuteNonQuery();
        }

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

    internal void SetRogaineRules(long eventId, RogaineRules rules)
    {
        if (rules.LimitMinutes is < 1 or > RogaineRules.MaxLimitMinutes ||
            rules.MaxOvertimeMinutes is < 0 or > RogaineRules.MaxLimitMinutes ||
            rules.PenaltyPerMinute is < 0 or > RogaineRules.MaxPoints || rules.MaxTeamControlIntervalMinutes is < 0)
            throw new RegistrationException("Перевірте ліміт часу, допустиме перевищення, штраф та інтервал на КП.");

        using var connection = Open();
        using var update = Command(connection, """
            UPDATE rogaine_rules SET limit_minutes = $limit, penalty_per_minute = $penalty, max_overtime_minutes = $maximum,
                max_team_control_interval_minutes = $interval
            WHERE competition_id = $event AND EXISTS (SELECT 1 FROM competitions WHERE id = $event AND is_trashed = 0)
                AND ($interval IS NULL OR EXISTS (SELECT 1 FROM team_rogaine_settings WHERE competition_id = $event))
            """, ("$event", eventId), ("$limit", rules.LimitMinutes), ("$penalty", rules.PenaltyPerMinute),
            ("$maximum", rules.MaxOvertimeMinutes), ("$interval", rules.MaxTeamControlIntervalMinutes));
        if (update.ExecuteNonQuery() != 1)
            throw new RegistrationException("Рогейн уже недоступний.");
        NotifyResultsChanged(eventId);
    }

    private static void SeedRogaineControlScores(SqliteConnection connection, SqliteTransaction transaction, long eventId,
        IEnumerable<CourseControl> controls)
    {
        using var existing = Command(connection, "SELECT station_code FROM rogaine_control_scores WHERE competition_id = $event", ("$event", eventId));
        existing.Transaction = transaction;
        var scoredCodes = new HashSet<int>();
        using (var rows = existing.ExecuteReader())
            while (rows.Read())
                scoredCodes.Add(rows.GetInt32(0));

        foreach (var group in controls.GroupBy(control => control.Code))
        {
            if (scoredCodes.Contains(group.Key))
                continue;
            var scores = group.Select(control => control.Points).OfType<int>().Distinct().Take(2).ToArray();
            if (scores.Length > 1)
                throw new RegistrationException($"У файлі для коду {group.Key} задано різні бали.");
            WriteRogainePoints(connection, transaction, eventId, group.Key, scores.FirstOrDefault(group.Key / 10), replace: false);
        }
    }

    private static void WriteRogainePoints(SqliteConnection connection, SqliteTransaction transaction, long eventId,
        int code, int points, bool replace)
    {
        if (points < 0)
            throw new RegistrationException($"Бали за КП {code} мають бути цілим невід’ємним числом.");

        using var save = Command(connection, """
            INSERT INTO rogaine_control_scores(competition_id, station_code, points) VALUES ($event, $code, $points)
            ON CONFLICT(competition_id, station_code) DO UPDATE SET points = excluded.points WHERE $replace
            """, ("$event", eventId), ("$code", code), ("$points", points), ("$replace", replace));
        save.Transaction = transaction;
        save.ExecuteNonQuery();
    }
}
