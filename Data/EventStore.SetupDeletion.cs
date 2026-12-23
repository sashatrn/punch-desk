using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

internal sealed record ClassRemoval(RaceClass Group, long ActiveParticipants, long ArchivedParticipants);
internal sealed record CourseRemoval(Course Course, IReadOnlyList<RaceClass> Groups, bool HasReadouts);
internal sealed record ControlPointRemoval(ControlPoint Point, IReadOnlyList<string> Courses, long ReadoutCount);

public sealed partial class EventStore
{
    internal ClassRemoval GetClassRemoval(long eventId, long classId)
    {
        using var connection = Open();
        return ReadClassRemoval(connection, null, eventId, classId);
    }

    internal void DeleteClass(long eventId, ClassRemoval expected, RaceClass? destination)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var current = ReadClassRemoval(connection, transaction, eventId, expected.Group.Id);
        if (current != expected)
            throw new RegistrationException("Дані групи змінилися. Відкрийте видалення ще раз.");

        if (current.ActiveParticipants + current.ArchivedParticipants > 0)
        {
            if (destination is null || destination.Id == current.Group.Id)
                throw new RegistrationException("Виберіть іншу групу для перенесення учасників.");
            if (ReadClassRemoval(connection, transaction, eventId, destination.Id).Group != destination)
                throw new RegistrationException("Дані групи призначення змінилися. Відкрийте видалення ще раз.");

            using var move = Command(connection, """
                UPDATE participants SET class_id = $destination WHERE competition_id = $event AND class_id = $id
                """, ("$destination", destination.Id), ("$event", eventId), ("$id", current.Group.Id));
            move.Transaction = transaction;
            move.ExecuteNonQuery();
        }

        using var delete = Command(connection, "DELETE FROM race_classes WHERE competition_id = $event AND id = $id",
            ("$event", eventId), ("$id", current.Group.Id));
        delete.Transaction = transaction;
        delete.ExecuteNonQuery();
        transaction.Commit();
        NotifyResultsChanged(eventId);
    }

    internal CourseRemoval GetCourseRemoval(long eventId, long courseId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadCourseRemoval(connection, transaction, eventId, courseId);
    }

    internal void DeleteCourse(long eventId, CourseRemoval expected, Course? destination)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var current = ReadCourseRemoval(connection, transaction, eventId, expected.Course.Id);
        if (current.HasReadouts)
            throw new RegistrationException("У групах цієї дистанції є зчитки. Видалення змінило б їхню звірку й результати.");
        if (current.Course != expected.Course || !current.Groups.SequenceEqual(expected.Groups))
            throw new RegistrationException("Дані дистанції або її груп змінилися. Відкрийте видалення ще раз.");

        if (current.Groups.Count > 0)
        {
            if (destination is null || destination.Id == current.Course.Id)
                throw new RegistrationException("Виберіть іншу дистанцію для груп.");
            if (ReadCourseRemoval(connection, transaction, eventId, destination.Id).Course != destination)
                throw new RegistrationException("Дані дистанції призначення змінилися. Відкрийте видалення ще раз.");

            using var move = Command(connection, """
                UPDATE race_classes SET course_id = $destination WHERE competition_id = $event AND course_id = $id
                """, ("$destination", destination.Id), ("$event", eventId), ("$id", current.Course.Id));
            move.Transaction = transaction;
            move.ExecuteNonQuery();
        }

        using var delete = Command(connection, "DELETE FROM courses WHERE competition_id = $event AND id = $id",
            ("$event", eventId), ("$id", current.Course.Id));
        delete.Transaction = transaction;
        delete.ExecuteNonQuery();
        transaction.Commit();
        NotifyResultsChanged(eventId);
    }

    internal ControlPointRemoval GetControlPointRemoval(long eventId, long pointId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadControlPointRemoval(connection, transaction, eventId, pointId);
    }

    internal void DeleteControlPoint(long eventId, ControlPoint expected)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var current = ReadControlPointRemoval(connection, transaction, eventId, expected.Id);
        if (current.Point != expected)
            throw new RegistrationException("Дані КП змінилися. Відкрийте видалення ще раз.");
        if (current.Courses.Count > 0 || current.ReadoutCount > 0)
            throw new RegistrationException("КП використовується в дистанціях або зчитках. Відкрийте видалення ще раз, щоб побачити залежності.");

        using var delete = Command(connection, "DELETE FROM control_points WHERE competition_id = $event AND id = $id",
            ("$event", eventId), ("$id", expected.Id));
        delete.Transaction = transaction;
        delete.ExecuteNonQuery();
        transaction.Commit();
    }

    private static ClassRemoval ReadClassRemoval(SqliteConnection connection, SqliteTransaction? transaction, long eventId, long classId)
    {
        using var command = Command(connection, """
            SELECT g.id, g.name, c.id, c.name, g.team_category,
                   COUNT(p.id) FILTER (WHERE p.is_archived = 0), COUNT(p.id) FILTER (WHERE p.is_archived = 1)
            FROM race_classes g JOIN courses c ON c.competition_id = g.competition_id AND c.id = g.course_id
            LEFT JOIN participants p ON p.competition_id = g.competition_id AND p.class_id = g.id
            WHERE g.competition_id = $event AND g.id = $id GROUP BY g.id
            """, ("$event", eventId), ("$id", classId));
        command.Transaction = transaction;
        using var row = command.ExecuteReader();
        if (!row.Read())
            throw new RegistrationException("Групи немає в цьому змаганні.");
        return new ClassRemoval(ReadRaceClass(row), row.GetInt64(5), row.GetInt64(6));
    }

    private static CourseRemoval ReadCourseRemoval(SqliteConnection connection, SqliteTransaction transaction, long eventId, long courseId)
    {
        var target = ReadCourseImportTargets(connection, eventId, transaction).FirstOrDefault(item => item.Course.Id == courseId)
            ?? throw new RegistrationException("Дистанції немає в цьому змаганні.");
        using var command = Command(connection, """
            SELECT g.id, g.name, c.id, c.name, g.team_category
            FROM race_classes g JOIN courses c ON c.competition_id = g.competition_id AND c.id = g.course_id
            WHERE g.competition_id = $event AND g.course_id = $id ORDER BY g.name, g.id
            """, ("$event", eventId), ("$id", courseId));
        command.Transaction = transaction;
        using var rows = command.ExecuteReader();
        var groups = new List<RaceClass>();
        while (rows.Read())
            groups.Add(ReadRaceClass(rows));
        return new CourseRemoval(target.Course, groups, target.HasReadouts);
    }

    private static ControlPointRemoval ReadControlPointRemoval(SqliteConnection connection, SqliteTransaction transaction,
        long eventId, long pointId)
    {
        var point = ReadControlPoints(connection, eventId, transaction).FirstOrDefault(item => item.Id == pointId)
            ?? throw new RegistrationException("КП немає в цьому змаганні.");
        using var links = Command(connection, """
            SELECT DISTINCT c.name FROM course_points p JOIN courses c ON c.competition_id = p.competition_id AND c.id = p.course_id
            WHERE p.competition_id = $event AND p.point_id = $id ORDER BY c.name
            """, ("$event", eventId), ("$id", pointId));
        links.Transaction = transaction;
        var courses = new List<string>();
        using (var rows = links.ExecuteReader())
            while (rows.Read())
                courses.Add(rows.GetString(0));

        using var readouts = Command(connection, """
            SELECT COUNT(DISTINCT r.id) FROM card_readouts r JOIN card_punches p ON p.readout_id = r.id
            WHERE r.competition_id = $event AND p.code = $code
            """, ("$event", eventId), ("$code", point.Code));
        readouts.Transaction = transaction;
        return new ControlPointRemoval(point, courses, (long)readouts.ExecuteScalar()!);
    }
}
