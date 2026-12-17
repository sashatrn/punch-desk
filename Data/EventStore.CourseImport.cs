using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

internal sealed record CourseImportTarget(Course Course, bool HasReadouts);

internal sealed record CourseImportChange(string Name, IReadOnlyList<CourseControl> Controls, CourseImportTarget? Replace = null,
    IReadOnlyList<ControlPoint>? OtherPoints = null);

internal sealed record CourseImportResult(int Added, int Replaced, int GroupsAdded = 0, int GroupConflicts = 0);

public sealed partial class EventStore
{
    internal IReadOnlyList<CourseImportTarget> GetCourseImportTargets(long eventId)
    {
        using var connection = Open();
        return ReadCourseImportTargets(connection, eventId);
    }

    internal CourseImportResult ImportCourses(long eventId, IReadOnlyList<CourseImportChange> changes,
        bool createGroups = false, IReadOnlyList<Course>? matchingCourses = null)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var existing = ReadCourseImportTargets(connection, eventId, transaction)
            .ToDictionary(target => target.Course.Name, StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var groupTargets = new Dictionary<long, string>();
        var added = 0;
        var replaced = 0;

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

                var courseId = InsertCourse(connection, eventId, name, change.Controls, transaction);
                if (createGroups)
                    groupTargets.Add(courseId, name);
                added++;
                continue;
            }

            if (current is null || current.Course != expected.Course)
                throw new RegistrationException($"Дистанція «{name}» змінилася після відкриття перегляду. Відкрийте імпорт знову.");
            if (current.HasReadouts && !expected.HasReadouts)
                throw new RegistrationException($"Для дистанції «{name}» з’явилися зчитки. Відкрийте імпорт знову, щоб переглянути наслідки заміни.");

            UpdateCourse(connection, eventId, current.Course.Id, current.Course.Name, change.Controls, transaction);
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

            using var group = Command(connection, """
                SELECT course_id FROM race_classes WHERE competition_id = $event AND name = $name
                """, ("$event", eventId));
            group.Transaction = transaction;
            var groupName = group.Parameters.Add("$name", SqliteType.Text);
            foreach (var (courseId, name) in groupTargets)
            {
                groupName.Value = name;
                if (group.ExecuteScalar() is long linkedCourseId)
                {
                    if (linkedCourseId != courseId)
                        groupConflicts++;
                    continue;
                }
                InsertClass(connection, eventId, name, courseId, transaction);
                groupsAdded++;
            }
        }

        transaction.Commit();
        if (replaced > 0)
            NotifyResultsChanged(eventId);

        return new CourseImportResult(added, replaced, groupsAdded, groupConflicts);
    }

    private static List<CourseImportTarget> ReadCourseImportTargets(SqliteConnection connection, long eventId,
        SqliteTransaction? transaction = null)
    {
        using var command = Command(connection, """
            SELECT c.id, c.name, c.controls, c.control_names, EXISTS(
                SELECT 1
                FROM race_classes g
                JOIN participants p ON p.competition_id = g.competition_id AND p.class_id = g.id
                JOIN card_readouts r ON r.competition_id = p.competition_id AND r.participant_id = p.id
                WHERE g.competition_id = c.competition_id AND g.course_id = c.id
            )
            FROM course_sequences c WHERE c.competition_id = $event
            """, ("$event", eventId));
        command.Transaction = transaction;
        using var rows = command.ExecuteReader();
        var courses = new List<CourseImportTarget>();
        while (rows.Read())
            courses.Add(new CourseImportTarget(ReadCourse(rows, 0), rows.GetBoolean(4)));

        return courses;
    }
}
