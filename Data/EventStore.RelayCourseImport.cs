using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

internal sealed record RelayCourseReservation(int Bib, long GroupId, IReadOnlyList<long> CourseIds);
internal sealed record RelayCourseImportGroup(long? Id, string Name);
internal sealed record RelayCourseImportTeam(int Bib, RelayCourseImportGroup Group, IReadOnlyList<string> Courses);
internal sealed record RelayCourseImportPlan(IReadOnlyList<RelayCourseImportTeam> Teams,
    IReadOnlyList<RelayCourseReservation>? ExpectedReservations = null, IReadOnlyList<Course>? ExpectedCourses = null);
internal sealed record RelayCourseImportRow(int Bib, string Group, string Courses, string Status, bool IsError);
internal sealed record RelayCourseImportState(IReadOnlyList<RelayGroup> Groups, IReadOnlyList<RelayTeam> Teams,
    IReadOnlyList<RelayCourseReservation> Reservations, IReadOnlySet<long> TeamsWithReadouts);
internal sealed record RelayMapList(Competition Competition, IReadOnlyList<RelayGroup> Groups,
    IReadOnlyList<RelayCourseReservation> Reservations, IReadOnlyList<Course> Courses);

public sealed partial class EventStore
{
    internal IReadOnlyList<RelayCourseReservation> GetRelayCourseReservations(long eventId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadRelayCourseReservations(connection, transaction, eventId);
    }

    internal RelayMapList GetRelayMapList(long eventId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        if (ReadResultsCompetition(connection, transaction, eventId) is not { IsRelay: true } competition)
            throw new RegistrationException("Естафета вже недоступна.");
        var stage = GetStageId(connection, transaction, eventId);
        return new RelayMapList(competition, ReadRelayGroups(connection, transaction, eventId),
            ReadRelayCourseReservations(connection, transaction, eventId), ReadRelayCourses(connection, transaction, eventId, stage).Values.ToArray());
    }

    private static RelayCourseReservation[] ReadRelayCourseReservations(SqliteConnection connection, SqliteTransaction transaction, long eventId)
    {
        using var command = Command(connection, """
            SELECT team_number, class_id, course_id FROM relay_course_assignments
            WHERE competition_id = $event ORDER BY team_number, leg_number
            """, ("$event", eventId));
        command.Transaction = transaction;
        using var reader = command.ExecuteReader();
        var rows = new List<(int Bib, long Group, long Course)>();
        while (reader.Read())
            rows.Add((reader.GetInt32(0), reader.GetInt64(1), reader.GetInt64(2)));
        return rows.GroupBy(row => (row.Bib, row.Group))
            .Select(group => new RelayCourseReservation(group.Key.Bib, group.Key.Group, group.Select(row => row.Course).ToArray())).ToArray();
    }

    internal RelayCourseImportState GetRelayCourseImportState(long eventId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadRelayCourseImportState(connection, transaction, eventId);
    }

    private static RelayCourseImportState ReadRelayCourseImportState(SqliteConnection connection, SqliteTransaction transaction, long eventId)
    {
        using var command = Command(connection, """
            SELECT DISTINCT m.team_id FROM relay_members m JOIN card_readouts r
                ON r.competition_id = m.competition_id AND r.participant_id = m.participant_id
            WHERE m.competition_id = $event
            """, ("$event", eventId));
        command.Transaction = transaction;
        var read = new HashSet<long>();
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                read.Add(reader.GetInt64(0));
        return new RelayCourseImportState(ReadRelayGroups(connection, transaction, eventId), ReadRelayTeams(connection, transaction, eventId),
            ReadRelayCourseReservations(connection, transaction, eventId), read);
    }

    internal static RelayCourseImportRow[] ReviewRelayCourseImport(RelayCourseImportState state,
        IReadOnlyList<RelayCourseImportTeam> incoming, IReadOnlyDictionary<string, long?> courses)
    {
        var stored = state.Reservations.ToDictionary(row => row.Bib);
        var forkingGroups = state.Reservations.Select(row => row.GroupId).ToHashSet();
        var teams = state.Teams.ToDictionary(team => team.Number);
        var existingGroups = state.Groups.ToDictionary(group => group.Name, StringComparer.OrdinalIgnoreCase);
        var duplicateBibs = incoming.GroupBy(row => row.Bib).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
        var incomingBibs = incoming.Select(row => row.Bib).ToHashSet();
        var mixedLegCounts = incoming.GroupBy(row => row.Group.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Select(row => row.Courses.Count).Distinct().Count() > 1)
            .Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return incoming.Select(row =>
        {
            var group = existingGroups.GetValueOrDefault(row.Group.Name);
            var team = teams.GetValueOrDefault(row.Bib);
            var reservation = stored.GetValueOrDefault(row.Bib);
            if (row.Group.Id != group?.Id)
                return Error("Група змінилася після відкриття перегляду.");
            if (row.Bib <= 0 || duplicateBibs.Contains(row.Bib))
                return Error("Номер команди має бути унікальним додатним числом.");
            if (row.Courses.Count < 2 || mixedLegCounts.Contains(row.Group.Name) ||
                (group is { LegCount: > 0 } && group.LegCount != row.Courses.Count))
                return Error("Кількість етапів не збігається з налаштуваннями групи або іншими командами.");
            if (row.Courses.Any(name => !courses.ContainsKey(name)))
                return Error("Виберіть усі дистанції цієї комбінації.");
            if ((team is not null && team.GroupId != row.Group.Id) || (reservation is not null && reservation.GroupId != row.Group.Id))
                return Error("Цей номер уже належить іншій групі.");

            var assigned = row.Courses.Select(name => courses[name]);
            IReadOnlyList<long>? prior = reservation?.CourseIds;
            if (prior is null && group is not null && !forkingGroups.Contains(group.Id))
                prior = group.CourseIds;
            var same = prior is not null && prior.Select(id => (long?)id).SequenceEqual(assigned);
            if (team is not null && state.TeamsWithReadouts.Contains(team.Id) && !same)
                return Error("Команда має зчитки. Зміна варіанта змінила б їхню звірку.");
            if (group is not null && !forkingGroups.Contains(group.Id) && state.Teams.Any(other =>
                other.GroupId == group.Id && state.TeamsWithReadouts.Contains(other.Id) && !incomingBibs.Contains(other.Number)))
                return Error("У групі є команда зі зчитками, для якої у файлі бракує призначення.");
            var status = reservation is not null && same ? "Уже імпортовано"
                : reservation is not null ? "Оновити варіанти"
                : team is not null ? $"Прив’язати · {team.Name}" : "Зарезервувати номер";
            return new RelayCourseImportRow(row.Bib, row.Group.Name, string.Join(" → ", row.Courses), status, false);

            RelayCourseImportRow Error(string message) =>
                new(row.Bib, row.Group.Name, string.Join(" → ", row.Courses), message, true);
        }).ToArray();
    }

    private (int GroupsAdded, int Reservations) ImportRelayCourseAssignments(SqliteConnection connection,
        SqliteTransaction transaction, long eventId, RelayCourseImportPlan plan)
    {
        EnsureActiveRelay(connection, transaction, eventId);
        var state = ReadRelayCourseImportState(connection, transaction, eventId);
        var assignments = plan.Teams;
        if (plan.ExpectedReservations is { } expected)
        {
            var before = expected.ToDictionary(row => row.Bib);
            var now = state.Reservations.ToDictionary(row => row.Bib);
            foreach (var assignment in assignments)
            {
                var old = before.GetValueOrDefault(assignment.Bib);
                var current = now.GetValueOrDefault(assignment.Bib);
                if (old?.GroupId != current?.GroupId || (old is not null && current is not null && !old.CourseIds.SequenceEqual(current.CourseIds)))
                    throw new RegistrationException($"Призначення команди № {assignment.Bib} змінилося. Відкрийте попередній перегляд знову.");
            }
        }
        var courses = ReadCourseImportTargets(connection, eventId, transaction)
            .ToDictionary(target => target.Course.Name, target => (long?)target.Course.Id, StringComparer.OrdinalIgnoreCase);
        var review = ReviewRelayCourseImport(state, assignments, courses);
        if (review.FirstOrDefault(row => row.IsError) is { } problem)
            throw new RegistrationException($"Команда № {problem.Bib} · {problem.Status}");

        var stage = GetStageId(connection, transaction, eventId);
        var added = 0;
        foreach (var family in assignments.GroupBy(row => row.Group))
        {
            var group = state.Groups.FirstOrDefault(item => item.Id == family.Key.Id);
            var first = family.First().Courses.Select(name => courses[name]!.Value).ToArray();
            var groupId = group?.Id ?? InsertClass(connection, eventId, family.Key.Name, first[0], transaction);
            if (group is null)
                added++;
            if (group is null or { LegCount: 0 })
                WriteRelayGroup(connection, transaction, eventId, stage, groupId, group?.Start, first);

            foreach (var team in family)
            {
                for (var index = 0; index < team.Courses.Count; index++)
                {
                    using var insert = Command(connection, """
                        INSERT INTO relay_course_assignments(competition_id, team_number, class_id, leg_number, course_id)
                        VALUES ($event, $bib, $class, $leg, $course)
                        ON CONFLICT(competition_id, team_number, leg_number) DO UPDATE SET course_id = excluded.course_id
                        WHERE relay_course_assignments.course_id <> excluded.course_id
                        """, ("$event", eventId), ("$bib", team.Bib), ("$class", groupId), ("$leg", index + 1),
                        ("$course", courses[team.Courses[index]]));
                    insert.Transaction = transaction;
                    insert.ExecuteNonQuery();
                }
            }
        }
        return (added, assignments.Count);
    }
}
