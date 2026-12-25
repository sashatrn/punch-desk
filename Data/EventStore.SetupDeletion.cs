using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

internal sealed record ClassRemoval(RaceClass Group, long ActiveParticipants, long ArchivedParticipants)
{
    internal long ReservedRelayNumbers { get; init; }
}
internal sealed record CourseRemoval(Course Course, IReadOnlyList<RaceClass> Groups, bool HasReadouts);
internal sealed record ControlPointRemoval(ControlPoint Point, IReadOnlyList<string> Courses, long ReadoutCount);

public sealed partial class EventStore
{
    internal ClassRemoval GetClassRemoval(long eventId, long classId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        EnsureClassHasNoRogaineTeams(connection, transaction, eventId, classId);
        return ReadClassRemoval(connection, transaction, eventId, classId);
    }

    internal void DeleteClass(long eventId, ClassRemoval expected, RaceClass? destination)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        EnsureClassHasNoRogaineTeams(connection, transaction, eventId, expected.Group.Id);
        var current = ReadClassRemoval(connection, transaction, eventId, expected.Group.Id);
        if (current != expected)
            throw new RegistrationException("Дані групи змінилися. Відкрийте видалення ще раз.");

        if (current.ActiveParticipants + current.ArchivedParticipants > 0)
        {
            if (destination is null || destination.Id == current.Group.Id)
                throw new RegistrationException("Виберіть іншу групу для перенесення учасників.");
            if (ReadClassRemoval(connection, transaction, eventId, destination.Id).Group != destination)
                throw new RegistrationException("Дані групи призначення змінилися. Відкрийте видалення ще раз.");

            using var missingCourse = Command(connection, """
                SELECT s.name FROM competition_stages s
                WHERE s.competition_id = $event AND NOT EXISTS (
                    SELECT 1 FROM stage_group_courses sc WHERE sc.stage_id = s.id AND sc.class_id = $destination)
                AND EXISTS (
                    SELECT 1 FROM participants p WHERE p.competition_id = $event AND p.class_id = $id AND (
                        EXISTS (SELECT 1 FROM participant_starts x WHERE x.stage_id = s.id AND x.participant_id = p.id)
                        OR EXISTS (SELECT 1 FROM card_readouts r WHERE r.stage_id = s.id AND r.participant_id = p.id)))
                ORDER BY s.stage_number LIMIT 1
                """, ("$event", eventId), ("$id", current.Group.Id), ("$destination", destination.Id));
            missingCourse.Transaction = transaction;
            if (missingCourse.ExecuteScalar() is string stageName)
                throw new RegistrationException($"Спочатку призначте групі «{destination.Name}» дистанцію на етапі «{stageName}», де вже є старти або зчитки.");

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

    private static void EnsureClassHasNoRogaineTeams(SqliteConnection connection, SqliteTransaction transaction, long eventId, long classId)
    {
        using var command = Command(connection, """
            SELECT 1 FROM rogaine_teams WHERE competition_id = $event AND class_id = $class
            UNION ALL SELECT 1 FROM relay_teams WHERE competition_id = $event AND class_id = $class LIMIT 1
            """, ("$event", eventId), ("$class", classId));
        command.Transaction = transaction;
        if (command.ExecuteScalar() is 1L)
            throw new RegistrationException("Перед видаленням групи призначте її командам іншу групу.");
    }

    internal CourseRemoval GetCourseRemoval(long eventId, long courseId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        EnsureCourseHasNoRelayLegs(connection, transaction, eventId, courseId);
        return ReadCourseRemoval(connection, transaction, eventId, courseId);
    }

    internal void DeleteCourse(long eventId, CourseRemoval expected, Course? destination)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        EnsureCourseHasNoRelayLegs(connection, transaction, eventId, expected.Course.Id);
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
                UPDATE stage_group_courses SET course_id = $destination WHERE competition_id = $event AND course_id = $id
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

    private static void EnsureCourseHasNoRelayLegs(SqliteConnection connection, SqliteTransaction transaction, long eventId, long courseId)
    {
        using var command = Command(connection, """
            SELECT 1 FROM relay_legs WHERE competition_id = $event AND course_id = $course
            UNION ALL SELECT 1 FROM relay_course_assignments WHERE competition_id = $event AND course_id = $course LIMIT 1
            """,
            ("$event", eventId), ("$course", courseId));
        command.Transaction = transaction;
        if (command.ExecuteScalar() is 1L)
            throw new RegistrationException("Спочатку замініть дистанцію на етапах естафети, де її призначено.");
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

    private ClassRemoval ReadClassRemoval(SqliteConnection connection, SqliteTransaction? transaction, long eventId, long classId)
    {
        using var command = Command(connection, """
            SELECT g.id, g.name, COALESCE(c.id, 0), COALESCE(c.name, '—'), g.team_category,
                   COUNT(p.id) FILTER (WHERE p.is_archived = 0), COUNT(p.id) FILTER (WHERE p.is_archived = 1),
                   (SELECT COUNT(DISTINCT a.team_number) FROM relay_course_assignments a
                    WHERE a.competition_id = g.competition_id AND a.class_id = g.id)
            FROM race_classes g LEFT JOIN stage_group_courses sc ON sc.class_id = g.id AND sc.stage_id = $stage
            LEFT JOIN courses c ON c.id = sc.course_id
            LEFT JOIN participants p ON p.competition_id = g.competition_id AND p.class_id = g.id
            WHERE g.competition_id = $event AND g.id = $id GROUP BY g.id
            """, ("$event", eventId), ("$id", classId), ("$stage", GetStageId(connection, transaction, eventId)));
        command.Transaction = transaction;
        using var row = command.ExecuteReader();
        if (!row.Read())
            throw new RegistrationException("Групи немає в цьому змаганні.");
        return new ClassRemoval(ReadRaceClass(row), row.GetInt64(5), row.GetInt64(6)) { ReservedRelayNumbers = row.GetInt64(7) };
    }

    private CourseRemoval ReadCourseRemoval(SqliteConnection connection, SqliteTransaction transaction, long eventId, long courseId)
    {
        var target = ReadCourseImportTargets(connection, eventId, transaction).FirstOrDefault(item => item.Course.Id == courseId)
            ?? throw new RegistrationException("Дистанції немає в цьому змаганні.");
        using var command = Command(connection, """
            SELECT g.id, g.name, c.id, c.name, g.team_category
            FROM stage_group_courses sc JOIN race_classes g ON g.id = sc.class_id JOIN courses c ON c.id = sc.course_id
            WHERE g.competition_id = $event AND sc.course_id = $id ORDER BY g.name, g.id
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
