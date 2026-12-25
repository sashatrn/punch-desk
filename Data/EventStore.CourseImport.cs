using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

internal sealed record CourseImportTarget(Course Course, bool HasReadouts);

internal sealed record CourseImportChange(string Name, IReadOnlyList<CourseControl> Controls, CourseImportTarget? Replace = null,
    IReadOnlyList<ControlPoint>? OtherPoints = null, double? LengthMeters = null);

internal sealed record CourseImportResult(int Added, int Replaced, int GroupsAdded = 0, int GroupConflicts = 0)
{
    internal int RelayReservations { get; init; }
}

public sealed partial class EventStore
{
    private static void InitializeCourseLength(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var column = Command(connection, "SELECT COUNT(*) FROM pragma_table_info('courses') WHERE name = 'length_meters'");
        column.Transaction = transaction;
        if (column.ExecuteScalar() is not 0L)
            return;

        using var migrate = Command(connection, """
            ALTER TABLE courses ADD COLUMN length_meters REAL CHECK(length_meters >= 0);
            DROP VIEW IF EXISTS course_sequences;
            """);
        migrate.Transaction = transaction;
        migrate.ExecuteNonQuery();
    }

    private static void InitializeCourseTimeLimit(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var query = Command(connection, """
            SELECT name FROM pragma_table_info('courses') WHERE name IN ('time_limit_minutes', 'rogaine_limit_minutes')
            ORDER BY name DESC LIMIT 1
            """);
        query.Transaction = transaction;
        var column = query.ExecuteScalar() as string;
        if (column == "time_limit_minutes")
            return;

        var change = column == "rogaine_limit_minutes"
            ? "ALTER TABLE courses RENAME COLUMN rogaine_limit_minutes TO time_limit_minutes;"
            : "ALTER TABLE courses ADD COLUMN time_limit_minutes INTEGER CHECK(time_limit_minutes BETWEEN 1 AND 10080);";
        using var migrate = Command(connection, "DROP VIEW IF EXISTS course_sequences;\n" + change);
        migrate.Transaction = transaction;
        migrate.ExecuteNonQuery();
    }

    private static double? GetMatchingCourseLength(SqliteConnection connection, SqliteTransaction transaction, long eventId,
        long courseId, IReadOnlyList<CourseControl> controls)
    {
        var codes = string.Join(' ', controls.Select(control => CourseControl.FormatCode(control.Code)));
        using var command = Command(connection, """
            SELECT length_meters FROM course_sequences WHERE competition_id = $event AND id = $course AND controls = $controls
            """, ("$event", eventId), ("$course", courseId), ("$controls", codes));
        command.Transaction = transaction;
        return command.ExecuteScalar() is double length ? length : null;
    }

    internal IReadOnlyList<CourseImportTarget> GetCourseImportTargets(long eventId)
    {
        using var connection = Open();
        return ReadCourseImportTargets(connection, eventId);
    }

    internal CourseImportResult ImportCourses(long eventId, IReadOnlyList<CourseImportChange> changes,
        bool createGroups = false, IReadOnlyList<Course>? matchingCourses = null, RelayCourseImportPlan? relay = null)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var existing = ReadCourseImportTargets(connection, eventId, transaction)
            .ToDictionary(target => target.Course.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var course in relay?.ExpectedCourses ?? [])
            if (!existing.TryGetValue(course.Name, out var current) || current.Course != course)
                throw new RegistrationException($"Дистанція «{course.Name}» змінилася. Відкрийте попередній перегляд знову.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var groupTargets = new Dictionary<long, string>();
        var added = 0;
        var replaced = 0;
        var seedRogaineScores = changes.Count > 0 && ReadResultsCompetition(connection, transaction, eventId)?.Rogaine is not null;

        foreach (var change in changes)
        {
            var name = Required(change.Name, "Введіть нову назву дистанції.");
            if (!names.Add(name))
                throw new RegistrationException($"Для кількох дистанцій вибрано назву «{name}». Змініть назву або пропустіть зайвий рядок.");

            if (change.OtherPoints is { Count: > 0 })
            {
                var points = ReadControlPoints(connection, eventId, transaction);
                foreach (var point in change.OtherPoints)
                    MergeControlPoint(connection, transaction, eventId, points, point);
            }
            existing.TryGetValue(name, out var current);
            if (change.Replace is not { } expected)
            {
                if (current is not null)
                    throw new RegistrationException($"Дистанція «{name}» уже існує. Виберіть іншу назву.");

                var courseId = InsertCourse(connection, eventId, name, change.Controls, transaction, lengthMeters: change.LengthMeters);
                if (createGroups)
                    groupTargets.Add(courseId, name);
                added++;
                continue;
            }

            if (current is null || current.Course != expected.Course)
                throw new RegistrationException($"Дистанція «{name}» змінилася після відкриття перегляду. Відкрийте імпорт знову.");
            if (current.HasReadouts && !expected.HasReadouts)
                throw new RegistrationException($"Для дистанції «{name}» з’явилися зчитки. Відкрийте імпорт знову, щоб переглянути наслідки заміни.");
            if (relay is { Teams.Count: > 0 } && current.HasReadouts &&
                !current.Course.GetControlCodes().SequenceEqual(change.Controls.Select(control => control.Code)))
                throw new RegistrationException($"Дистанція «{name}» має зчитки. Під час імпорту розсіювання її КП не можна змінити.");

            UpdateCourse(connection, eventId, current.Course.Id, current.Course.Name, change.Controls, transaction,
                lengthMeters: change.LengthMeters);
            if (createGroups)
                groupTargets.Add(current.Course.Id, current.Course.Name);
            replaced++;
        }

        var groupsAdded = 0;
        var groupConflicts = 0;
        if (createGroups)
        {
            foreach (var match in matchingCourses ?? [])
            {
                if (!existing.TryGetValue(match.Name, out var current) || current.Course != match)
                    throw new RegistrationException($"Дистанція «{match.Name}» змінилася після відкриття перегляду. Відкрийте імпорт знову.");
                groupTargets.TryAdd(match.Id, match.Name);
            }

            var stageId = GetStageId(connection, transaction, eventId);
            using var group = Command(connection, """
                SELECT g.id, sc.course_id FROM race_classes g
                LEFT JOIN stage_group_courses sc ON sc.class_id = g.id AND sc.stage_id = $stage
                WHERE g.competition_id = $event AND g.name = $name
                """, ("$event", eventId), ("$stage", stageId));
            group.Transaction = transaction;
            var groupName = group.Parameters.Add("$name", SqliteType.Text);
            foreach (var (courseId, name) in groupTargets)
            {
                groupName.Value = name;
                long? classId = null;
                long? linkedCourseId = null;
                using (var row = group.ExecuteReader())
                {
                    if (row.Read())
                    {
                        classId = row.GetInt64(0);
                        linkedCourseId = row.IsDBNull(1) ? null : row.GetInt64(1);
                    }
                }
                if (classId is null)
                {
                    InsertClass(connection, eventId, name, courseId, transaction);
                    groupsAdded++;
                }
                else if (linkedCourseId is null)
                    AssignStageCourse(connection, transaction, eventId, stageId, classId.Value, courseId);
                else if (linkedCourseId != courseId)
                    groupConflicts++;
            }
        }

        if (seedRogaineScores)
            SeedRogaineControlScores(connection, transaction, eventId, changes.SelectMany(change => change.Controls));

        var relayResult = relay is { Teams.Count: > 0 } ? ImportRelayCourseAssignments(connection, transaction, eventId, relay) : default;
        transaction.Commit();
        if (replaced > 0 || createGroups || seedRogaineScores || relayResult.Reservations > 0)
            NotifyResultsChanged(eventId);

        return new CourseImportResult(added, replaced, groupsAdded + relayResult.GroupsAdded, groupConflicts)
        {
            RelayReservations = relayResult.Reservations
        };
    }

    private List<CourseImportTarget> ReadCourseImportTargets(SqliteConnection connection, long eventId,
        SqliteTransaction? transaction = null)
    {
        using var command = Command(connection, """
            SELECT c.id, c.name, c.controls, c.control_names, c.length_meters, c.time_limit_minutes, EXISTS(
                SELECT 1
                FROM race_classes g
                JOIN stage_group_courses sc ON sc.class_id = g.id AND sc.stage_id = $stage
                JOIN participants p ON p.competition_id = g.competition_id AND p.class_id = g.id
                JOIN card_readouts r ON r.competition_id = p.competition_id AND r.participant_id = p.id
                WHERE g.competition_id = c.competition_id AND sc.course_id = c.id AND r.stage_id = $stage
                    AND NOT EXISTS (SELECT 1 FROM relay_competitions f WHERE f.competition_id = g.competition_id)
            ) OR EXISTS (
                SELECT 1 FROM relay_legs l
                JOIN relay_teams t ON t.competition_id = l.competition_id AND t.class_id = l.class_id
                JOIN relay_members m ON m.competition_id = t.competition_id AND m.team_id = t.id AND m.leg_number = l.leg_number
                JOIN card_readouts r ON r.competition_id = m.competition_id AND r.participant_id = m.participant_id
                LEFT JOIN relay_course_assignments a ON a.competition_id = t.competition_id AND a.team_number = t.team_number
                    AND a.class_id = t.class_id AND a.leg_number = l.leg_number
                WHERE l.competition_id = c.competition_id AND r.stage_id = $stage
                    AND CASE WHEN EXISTS (SELECT 1 FROM relay_course_assignments f
                        WHERE f.competition_id = t.competition_id AND f.class_id = t.class_id)
                        THEN a.course_id ELSE l.course_id END = c.id
            )
            FROM course_sequences c JOIN courses d ON d.id = c.id WHERE c.competition_id = $event AND d.stage_id = $stage
            """, ("$event", eventId), ("$stage", GetStageId(connection, transaction, eventId)));
        command.Transaction = transaction;
        using var rows = command.ExecuteReader();
        var courses = new List<CourseImportTarget>();
        while (rows.Read())
            courses.Add(new CourseImportTarget(ReadCourse(rows, 0), rows.GetBoolean(6)));

        return courses;
    }
}
