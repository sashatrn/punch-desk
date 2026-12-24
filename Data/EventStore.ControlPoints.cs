using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

public sealed partial class EventStore
{
    private static void InitializeControlPoints(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var schema = Command(connection, """
            CREATE TABLE IF NOT EXISTS control_points (
                id INTEGER PRIMARY KEY, competition_id INTEGER NOT NULL REFERENCES competitions(id),
                name TEXT NOT NULL, station_code INTEGER CHECK(station_code > 0), kind TEXT NOT NULL,
                latitude REAL, longitude REAL, map_x REAL, map_y REAL, map_unit TEXT,
                UNIQUE(competition_id, id)
            );
            CREATE TABLE IF NOT EXISTS course_points (
                competition_id INTEGER NOT NULL, course_id INTEGER NOT NULL, position INTEGER NOT NULL, point_id INTEGER NOT NULL,
                PRIMARY KEY(course_id, position),
                FOREIGN KEY(competition_id, course_id) REFERENCES courses(competition_id, id) ON DELETE CASCADE,
                FOREIGN KEY(competition_id, point_id) REFERENCES control_points(competition_id, id)
            );
            CREATE VIEW IF NOT EXISTS course_sequences AS
                SELECT c.id, c.name, c.competition_id,
                    (SELECT group_concat(p.station_code, ' ' ORDER BY cp.position) FROM course_points cp
                        JOIN control_points p ON p.id = cp.point_id WHERE cp.course_id = c.id) AS controls,
                    (SELECT json_group_array(p.name ORDER BY cp.position) FROM course_points cp
                        JOIN control_points p ON p.id = cp.point_id WHERE cp.course_id = c.id) AS control_names,
                    c.length_meters, c.time_limit_minutes
                FROM courses c;
            """);
        schema.Transaction = transaction;
        schema.ExecuteNonQuery();

        using var legacy = Command(connection, "SELECT name FROM pragma_table_info('courses') WHERE name IN ('controls', 'control_names')");
        legacy.Transaction = transaction;
        var columns = new HashSet<string>(StringComparer.Ordinal);
        using (var rows = legacy.ExecuteReader())
            while (rows.Read())
                columns.Add(rows.GetString(0));
        if (!columns.Contains("controls"))
            return;

        var courses = new List<(long EventId, Course Course)>();
        var names = columns.Contains("control_names") ? "control_names" : "NULL";
        using (var oldCourses = Command(connection, $"SELECT id, name, controls, {names}, length_meters, time_limit_minutes, competition_id FROM courses"))
        {
            oldCourses.Transaction = transaction;
            using var rows = oldCourses.ExecuteReader();
            while (rows.Read())
                courses.Add((rows.GetInt64(6), ReadCourse(rows, 0)));
        }
        foreach (var (eventId, course) in courses)
            WriteCoursePoints(connection, transaction, eventId, course.Id, course.GetControls());

        using var drop = Command(connection, columns.Contains("control_names")
            ? "ALTER TABLE courses DROP COLUMN controls; ALTER TABLE courses DROP COLUMN control_names;"
            : "ALTER TABLE courses DROP COLUMN controls;");
        drop.Transaction = transaction;
        drop.ExecuteNonQuery();
    }

    internal IReadOnlyList<ControlPoint> GetControlPoints(long eventId)
    {
        using var connection = Open();
        return ReadControlPoints(connection, eventId);
    }

    internal IReadOnlyList<ControlPoint> GetReceiptControlPoints(long eventId)
    {
        using var connection = Open();
        return ReadControlPoints(connection, eventId, stageId: GetStageId(connection, null, eventId));
    }

    private static List<ControlPoint> ReadControlPoints(SqliteConnection connection, long eventId, SqliteTransaction? transaction = null,
        long? stageId = null)
    {
        using var command = Command(connection, """
            SELECT p.id, p.name, p.station_code, p.kind, p.latitude, p.longitude, p.map_x, p.map_y, p.map_unit,
                scores.points, rules.competition_id IS NOT NULL AND p.kind = 'Control'
            FROM control_points p
            LEFT JOIN rogaine_rules rules ON rules.competition_id = p.competition_id
            LEFT JOIN rogaine_control_scores scores ON scores.competition_id = rules.competition_id
                AND scores.station_code = p.station_code AND p.kind = 'Control'
            WHERE p.competition_id = $event AND ($stage IS NULL
                OR EXISTS (SELECT 1 FROM course_points cp JOIN courses c ON c.id = cp.course_id
                           WHERE cp.point_id = p.id AND c.stage_id = $stage)
                OR NOT EXISTS (SELECT 1 FROM course_points cp WHERE cp.point_id = p.id))
            ORDER BY p.station_code IS NULL, p.station_code, p.name, p.id
            """, ("$event", eventId), ("$stage", stageId));
        command.Transaction = transaction;
        using var rows = command.ExecuteReader();
        var points = new List<ControlPoint>();
        while (rows.Read())
            points.Add(new ControlPoint(rows.GetString(1), rows.IsDBNull(2) ? null : rows.GetInt32(2), rows.GetString(3),
                rows.IsDBNull(4) ? null : new GeoPosition(rows.GetDouble(4), rows.GetDouble(5)),
                rows.IsDBNull(6) ? null : new MapPosition(rows.GetDouble(6), rows.GetDouble(7), rows.GetString(8)), rows.GetInt64(0))
            {
                AssignedPoints = rows.IsDBNull(9) ? null : rows.GetInt32(9), IsRogaineControl = rows.GetBoolean(10)
            });
        return points;
    }

    private static long SaveControlPoint(SqliteConnection connection, long eventId, ControlPoint point, SqliteTransaction? transaction = null)
    {
        var name = Required(point.Name, "Введіть назву КП.");
        if (point.Code is <= 0 || point.Kind == "Control" && point.Code is null)
            throw new RegistrationException("Введіть цілий додатний код станції.");
        using var command = Command(connection, point.Id == 0 ? """
            INSERT INTO control_points(competition_id, name, station_code, kind, latitude, longitude, map_x, map_y, map_unit)
            VALUES ($event, $name, $code, $kind, $lat, $lng, $x, $y, $unit) RETURNING id
            """ : """
            UPDATE control_points SET name = $name, station_code = $code, kind = $kind, latitude = $lat, longitude = $lng,
                map_x = $x, map_y = $y, map_unit = $unit WHERE id = $id AND competition_id = $event RETURNING id
            """, ("$event", eventId), ("$id", point.Id), ("$name", name), ("$code", point.Code), ("$kind", point.Kind),
            ("$lat", point.Position?.Latitude), ("$lng", point.Position?.Longitude), ("$x", point.MapPosition?.X),
            ("$y", point.MapPosition?.Y), ("$unit", point.MapPosition?.Unit));
        command.Transaction = transaction;
        return (long?)command.ExecuteScalar() ?? throw new RegistrationException("КП немає в цьому змаганні.");
    }

    internal void UpdateControlPoint(long eventId, ControlPoint point, int? points = null)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        SaveControlPoint(connection, eventId, point, transaction);
        if (points is int score && point is { Kind: "Control", Code: int code })
            WriteRogainePoints(connection, transaction, eventId, code, score, replace: true);
        transaction.Commit();
        NotifyResultsChanged(eventId);
    }

    private static long MergeControlPoint(SqliteConnection connection, SqliteTransaction transaction, long eventId,
        List<ControlPoint> points, ControlPoint incoming)
    {
        var index = points.FindIndex(point => point.CanMerge(incoming));
        if (index < 0)
        {
            var id = SaveControlPoint(connection, eventId, incoming, transaction);
            points.Add(incoming with { Id = id });
            return id;
        }

        var existing = points[index];
        var merged = existing with { Position = existing.Position ?? incoming.Position, MapPosition = existing.MapPosition ?? incoming.MapPosition };
        if (merged != existing)
        {
            SaveControlPoint(connection, eventId, merged, transaction);
            points[index] = merged;
        }
        return existing.Id;
    }

    private static void WriteCoursePoints(SqliteConnection connection, SqliteTransaction transaction, long eventId, long courseId,
        IReadOnlyList<CourseControl> controls, long? sourceId = null, bool codesOnly = false, long? stageId = null)
    {
        if (controls.Count == 0)
            throw new RegistrationException("Введіть коди КП у порядку проходження, наприклад 31 42 56.");

        var points = ReadControlPoints(connection, eventId, transaction, stageId);
        // IOF imports seed scores once for the whole file, where a code can occur in several courses.
        List<CourseControl>? newRogaineControls = codesOnly && ReadResultsCompetition(connection, transaction, eventId)?.Rogaine is not null
            ? [] : null;
        var previous = new Dictionary<int, Queue<long>>();
        if (codesOnly && sourceId.HasValue)
        {
            using var original = Command(connection, """
                SELECT p.station_code, p.id FROM course_points cp JOIN control_points p ON p.id = cp.point_id
                WHERE cp.competition_id = $event AND cp.course_id = $course ORDER BY cp.position
                """, ("$event", eventId), ("$course", sourceId.Value));
            original.Transaction = transaction;
            using var rows = original.ExecuteReader();
            while (rows.Read())
            {
                var code = rows.GetInt32(0);
                if (!previous.TryGetValue(code, out var ids))
                    previous.Add(code, ids = new Queue<long>());
                ids.Enqueue(rows.GetInt64(1));
            }
        }

        using var clear = Command(connection, "DELETE FROM course_points WHERE competition_id = $event AND course_id = $course",
            ("$event", eventId), ("$course", courseId));
        clear.Transaction = transaction;
        clear.ExecuteNonQuery();

        using var insert = Command(connection, """
            INSERT INTO course_points(competition_id, course_id, position, point_id) VALUES ($event, $course, $position, $point)
            """, ("$event", eventId), ("$course", courseId));
        insert.Transaction = transaction;
        var position = insert.Parameters.Add("$position", SqliteType.Integer);
        var pointId = insert.Parameters.Add("$point", SqliteType.Integer);
        for (var i = 0; i < controls.Count; i++)
        {
            var control = controls[i];
            position.Value = i;
            pointId.Value = Resolve(control);
            insert.ExecuteNonQuery();
        }

        if (newRogaineControls is { Count: > 0 })
            SeedRogaineControlScores(connection, transaction, eventId, newRogaineControls);

        long Resolve(CourseControl control)
        {
            if (codesOnly)
            {
                if (previous.TryGetValue(control.Code, out var oldIds) && oldIds.TryDequeue(out var oldId))
                    return oldId;
                var candidates = points.Where(point => point.Kind == "Control" && point.Code == control.Code).Take(2).ToArray();
                if (candidates.Length > 1)
                    throw new RegistrationException($"Код {control.Code} належить кільком КП. Уточніть коди в розділі «КП».");
                if (candidates.Length == 1)
                    return candidates[0].Id;
            }

            newRogaineControls?.Add(control);
            return MergeControlPoint(connection, transaction, eventId, points,
                new ControlPoint(control.Name, control.Code, Position: control.Position, MapPosition: control.MapPosition));
        }
    }
}
