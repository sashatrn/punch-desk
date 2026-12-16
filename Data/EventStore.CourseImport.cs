using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

internal sealed record CourseImportTarget(Course Course, bool HasReadouts);

internal sealed record CourseImportChange(string Name, string Controls, CourseImportTarget? Replace = null);

internal sealed record CourseImportResult(int Added, int Replaced);

public sealed partial class EventStore
{
    internal IReadOnlyList<CourseImportTarget> GetCourseImportTargets(long eventId)
    {
        using var connection = Open();
        return ReadCourseImportTargets(connection, eventId);
    }

    internal CourseImportResult ImportCourses(long eventId, IReadOnlyList<CourseImportChange> changes)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var existing = ReadCourseImportTargets(connection, eventId, transaction)
            .ToDictionary(target => target.Course.Name, StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var added = 0;
        var replaced = 0;

        foreach (var change in changes)
        {
            var name = Required(change.Name, "Введіть нову назву дистанції.");
            if (!names.Add(name))
                throw new RegistrationException($"Для кількох дистанцій вибрано назву «{name}». Змініть назву або пропустіть зайвий рядок.");

            existing.TryGetValue(name, out var current);
            if (change.Replace is not { } expected)
            {
                if (current is not null)
                    throw new RegistrationException($"Дистанція «{name}» уже існує. Виберіть іншу назву.");

                InsertCourse(connection, eventId, name, change.Controls, transaction);
                added++;
                continue;
            }

            if (current is null || current.Course != expected.Course)
                throw new RegistrationException($"Дистанція «{name}» змінилася після відкриття перегляду. Відкрийте імпорт знову.");
            if (current.HasReadouts && !expected.HasReadouts)
                throw new RegistrationException($"Для дистанції «{name}» з’явилися зчитки. Відкрийте імпорт знову, щоб переглянути наслідки заміни.");

            UpdateCourse(connection, eventId, current.Course.Id, current.Course.Name, change.Controls, transaction);
            replaced++;
        }

        transaction.Commit();
        if (replaced > 0)
            NotifyResultsChanged(eventId);

        return new CourseImportResult(added, replaced);
    }

    private static List<CourseImportTarget> ReadCourseImportTargets(SqliteConnection connection, long eventId,
        SqliteTransaction? transaction = null)
    {
        using var command = Command(connection, """
            SELECT c.id, c.name, c.controls, EXISTS(
                SELECT 1
                FROM race_classes g
                JOIN participants p ON p.competition_id = g.competition_id AND p.class_id = g.id
                JOIN card_readouts r ON r.competition_id = p.competition_id AND r.participant_id = p.id
                WHERE g.competition_id = c.competition_id AND g.course_id = c.id
            )
            FROM courses c WHERE c.competition_id = $event
            """, ("$event", eventId));
        command.Transaction = transaction;
        using var rows = command.ExecuteReader();
        var courses = new List<CourseImportTarget>();
        while (rows.Read())
            courses.Add(new CourseImportTarget(new Course(rows.GetInt64(0), rows.GetString(1), rows.GetString(2)), rows.GetBoolean(3)));

        return courses;
    }
}
