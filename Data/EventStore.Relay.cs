using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

internal sealed record RelayGroup(long Id, string Name, TimeOnly? Start, IReadOnlyList<long> CourseIds)
{
    public string StartLabel => Start is { } time ? StartDraw.FormatTime(time) : "";
    public int LegCount => CourseIds.Count;
}

internal sealed record RelayMember(int Leg, long ParticipantId, string FamilyName, string GivenName)
{
    public string Name => $"{FamilyName} {GivenName}";
}

internal sealed record RelayTeam(long Id, int Number, string Name, long GroupId, string Group, IReadOnlyList<RelayMember> Members)
{
    public string Roster => string.Join(" · ", Members.Select(member => $"{member.Leg}. {member.Name}"));
}

public sealed partial class EventStore
{
    private static void InitializeRelay(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = Command(connection, """
            CREATE TABLE IF NOT EXISTS relay_competitions (
                competition_id INTEGER PRIMARY KEY REFERENCES competitions(id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS relay_groups (
                competition_id INTEGER NOT NULL REFERENCES relay_competitions(competition_id) ON DELETE CASCADE,
                class_id INTEGER NOT NULL,
                start_second INTEGER CHECK(start_second >= 0 AND start_second < 86400),
                PRIMARY KEY(competition_id, class_id),
                FOREIGN KEY(competition_id, class_id) REFERENCES race_classes(competition_id, id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS relay_legs (
                competition_id INTEGER NOT NULL, class_id INTEGER NOT NULL,
                leg_number INTEGER NOT NULL CHECK(leg_number > 0), course_id INTEGER NOT NULL,
                PRIMARY KEY(competition_id, class_id, leg_number),
                FOREIGN KEY(competition_id, class_id) REFERENCES relay_groups(competition_id, class_id) ON DELETE CASCADE,
                FOREIGN KEY(competition_id, course_id) REFERENCES courses(competition_id, id)
            );
            CREATE TABLE IF NOT EXISTS relay_teams (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                competition_id INTEGER NOT NULL, class_id INTEGER NOT NULL,
                team_number INTEGER NOT NULL CHECK(team_number > 0), name TEXT NOT NULL,
                UNIQUE(competition_id, id), UNIQUE(competition_id, team_number),
                FOREIGN KEY(competition_id, class_id) REFERENCES relay_groups(competition_id, class_id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS relay_members (
                competition_id INTEGER NOT NULL, team_id INTEGER NOT NULL,
                leg_number INTEGER NOT NULL CHECK(leg_number > 0), participant_id INTEGER NOT NULL,
                PRIMARY KEY(competition_id, team_id, leg_number), UNIQUE(competition_id, participant_id),
                FOREIGN KEY(competition_id, team_id) REFERENCES relay_teams(competition_id, id) ON DELETE CASCADE,
                FOREIGN KEY(competition_id, participant_id) REFERENCES participants(competition_id, id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS relay_course_assignments (
                competition_id INTEGER NOT NULL, team_number INTEGER NOT NULL CHECK(team_number > 0),
                class_id INTEGER NOT NULL, leg_number INTEGER NOT NULL CHECK(leg_number > 0), course_id INTEGER NOT NULL,
                PRIMARY KEY(competition_id, team_number, leg_number),
                FOREIGN KEY(competition_id, class_id) REFERENCES relay_groups(competition_id, class_id) ON DELETE CASCADE,
                FOREIGN KEY(competition_id, course_id) REFERENCES courses(competition_id, id)
            );
            CREATE INDEX IF NOT EXISTS relay_course_assignments_group ON relay_course_assignments(competition_id, class_id);
            """);
        command.Transaction = transaction;
        command.ExecuteNonQuery();
    }

    internal IReadOnlyList<RelayGroup> GetRelayGroups(long eventId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadRelayGroups(connection, transaction, eventId);
    }

    private static RelayGroup[] ReadRelayGroups(SqliteConnection connection, SqliteTransaction transaction, long eventId)
    {
        using var query = Command(connection, """
            SELECT g.id, g.name, r.start_second, l.course_id
            FROM relay_competitions f JOIN race_classes g ON g.competition_id = f.competition_id
            LEFT JOIN relay_groups r ON r.competition_id = g.competition_id AND r.class_id = g.id
            LEFT JOIN relay_legs l ON l.competition_id = r.competition_id AND l.class_id = r.class_id
            WHERE f.competition_id = $event ORDER BY g.name, g.id, l.leg_number
            """, ("$event", eventId));
        query.Transaction = transaction;
        using var reader = query.ExecuteReader();
        var groups = new Dictionary<long, (string Name, TimeOnly? Start, List<long> Courses)>();
        while (reader.Read())
        {
            var id = reader.GetInt64(0);
            if (!groups.TryGetValue(id, out var group))
            {
                group = (reader.GetString(1), reader.IsDBNull(2) ? null : StartDraw.Time(reader.GetInt32(2)), []);
                groups.Add(id, group);
            }
            if (!reader.IsDBNull(3))
                group.Courses.Add(reader.GetInt64(3));
        }
        return groups.Select(pair => new RelayGroup(pair.Key, pair.Value.Name, pair.Value.Start, pair.Value.Courses)).ToArray();
    }

    internal void SaveRelayGroup(long eventId, long groupId, TimeOnly? start, IReadOnlyList<long> courses)
    {
        if (courses.Count < 2)
            throw new RegistrationException("Для естафети потрібно щонайменше два етапи.");
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        EnsureActiveRelay(connection, transaction, eventId);
        WriteRelayGroup(connection, transaction, eventId, GetStageId(connection, transaction, eventId), groupId, start, courses);
        transaction.Commit();
        NotifyResultsChanged(eventId);
    }

    private static void WriteRelayGroup(SqliteConnection connection, SqliteTransaction transaction, long eventId, long stage,
        long groupId, TimeOnly? start, IReadOnlyList<long> courses)
    {
        using var group = Command(connection, """
            INSERT INTO relay_groups(competition_id, class_id, start_second)
            SELECT $event, id, $start FROM race_classes WHERE competition_id = $event AND id = $class
            ON CONFLICT(competition_id, class_id) DO UPDATE SET start_second = excluded.start_second
            """, ("$event", eventId), ("$class", groupId), ("$start", start is { } time ? StartDraw.Seconds(time) : (int?)null));
        group.Transaction = transaction;
        if (group.ExecuteNonQuery() != 1)
            throw new RegistrationException("Групи вже немає в цьому змаганні.");
        using var overflow = Command(connection, """
            SELECT EXISTS (SELECT 1 FROM relay_members m JOIN relay_teams t
                ON t.competition_id = m.competition_id AND t.id = m.team_id
                WHERE t.competition_id = $event AND t.class_id = $class AND m.leg_number > $count)
                OR EXISTS (SELECT 1 FROM relay_course_assignments a
                    WHERE a.competition_id = $event AND a.class_id = $class
                    GROUP BY a.class_id HAVING MAX(a.leg_number) <> $count)
            """, ("$event", eventId), ("$class", groupId), ("$count", courses.Count));
        overflow.Transaction = transaction;
        if (overflow.ExecuteScalar() is 1L)
            throw new RegistrationException("Для зміни кількості етапів перевірте склад команд та імпортовані призначення карт.");
        using var clear = Command(connection, "DELETE FROM relay_legs WHERE competition_id = $event AND class_id = $class",
            ("$event", eventId), ("$class", groupId));
        clear.Transaction = transaction;
        clear.ExecuteNonQuery();
        for (var index = 0; index < courses.Count; index++)
        {
            using var insert = Command(connection, """
                INSERT INTO relay_legs(competition_id, class_id, leg_number, course_id)
                SELECT $event, $class, $leg, id FROM courses WHERE id = $course AND competition_id = $event AND stage_id = $stage
                """, ("$event", eventId), ("$class", groupId), ("$leg", index + 1), ("$course", courses[index]), ("$stage", stage));
            insert.Transaction = transaction;
            if (insert.ExecuteNonQuery() != 1)
                throw new RegistrationException($"Виберіть дистанцію для етапу {index + 1}.");
        }
    }

    internal IReadOnlyList<RelayTeam> GetRelayTeams(long eventId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadRelayTeams(connection, transaction, eventId);
    }

    private static RelayTeam[] ReadRelayTeams(SqliteConnection connection, SqliteTransaction transaction, long eventId)
    {
        using var query = Command(connection, """
            SELECT t.id, t.team_number, t.name, t.class_id, g.name, m.leg_number, m.participant_id, p.family_name, p.given_name
            FROM relay_teams t JOIN race_classes g ON g.competition_id = t.competition_id AND g.id = t.class_id
            LEFT JOIN relay_members m ON m.competition_id = t.competition_id AND m.team_id = t.id
            LEFT JOIN participants p ON p.competition_id = m.competition_id AND p.id = m.participant_id
            WHERE t.competition_id = $event ORDER BY t.team_number, m.leg_number
            """, ("$event", eventId));
        query.Transaction = transaction;
        using var reader = query.ExecuteReader();
        var teams = new Dictionary<long, (RelayTeam Team, List<RelayMember> Roster)>();
        while (reader.Read())
        {
            var id = reader.GetInt64(0);
            if (!teams.TryGetValue(id, out var entry))
            {
                var roster = new List<RelayMember>();
                entry = (new RelayTeam(id, reader.GetInt32(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4), roster), roster);
                teams.Add(id, entry);
            }
            if (!reader.IsDBNull(5))
                entry.Roster.Add(new RelayMember(reader.GetInt32(5), reader.GetInt64(6), reader.GetString(7), reader.GetString(8)));
        }
        return teams.Values.Select(entry => entry.Team).ToArray();
    }

    internal long SaveRelayTeam(long eventId, long? teamId, int number, string name, long groupId, IReadOnlyDictionary<int, long> roster)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        EnsureActiveRelay(connection, transaction, eventId);
        var groups = ReadRelayGroups(connection, transaction, eventId);
        var group = groups.SingleOrDefault(candidate => candidate.Id == groupId && candidate.LegCount >= 2)
            ?? throw new RegistrationException("Спочатку налаштуйте етапи вибраної групи.");
        var teams = ReadRelayTeams(connection, transaction, eventId);
        if (number <= 0 || teams.Any(team => team.Number == number && team.Id != teamId))
            throw new RegistrationException("Введіть унікальний додатний номер команди.");
        if (roster.Keys.Any(leg => leg < 1 || leg > group.LegCount) || roster.Values.Distinct().Count() != roster.Count)
            throw new RegistrationException("На кожен етап призначте окремого учасника.");
        var assigned = teams.Where(team => team.Id != teamId).SelectMany(team => team.Members).Select(member => member.ParticipantId).ToHashSet();
        if (roster.Values.Any(assigned.Contains))
            throw new RegistrationException("Учасник уже входить до іншої команди.");
        if (teamId is long existingId && teams.FirstOrDefault(team => team.Id == existingId) is { } existing &&
            (existing.Number != number || existing.GroupId != groupId))
        {
            var state = ReadRelayCourseImportState(connection, transaction, eventId);
            if (state.TeamsWithReadouts.Contains(existingId) && state.Reservations.Any(item => item.GroupId == groupId || item.GroupId == existing.GroupId))
                throw new RegistrationException("Команда має зчитки. Зміна номера або групи змінить призначені карти.");
        }
        var id = WriteRelayTeam(connection, transaction, eventId, teamId, number, name, groupId);
        using var clear = Command(connection, "DELETE FROM relay_members WHERE competition_id = $event AND team_id = $id",
            ("$event", eventId), ("$id", id));
        clear.Transaction = transaction;
        clear.ExecuteNonQuery();
        foreach (var (leg, participant) in roster)
            InsertRelayMember(connection, transaction, eventId, id, groupId, leg, participant);
        transaction.Commit();
        NotifyResultsChanged(eventId);
        return id;
    }

    private static long WriteRelayTeam(SqliteConnection connection, SqliteTransaction transaction,
        long eventId, long? teamId, int number, string name, long groupId)
    {
        name = Required(name, "Введіть назву команди.");
        using var reservation = Command(connection, """
            SELECT class_id FROM relay_course_assignments WHERE competition_id = $event AND team_number = $number LIMIT 1
            """, ("$event", eventId), ("$number", number));
        reservation.Transaction = transaction;
        if (reservation.ExecuteScalar() is long reservedGroup && reservedGroup != groupId)
            throw new RegistrationException($"Номер команди {number} зарезервовано для іншої групи.");
        using var write = Command(connection, teamId.HasValue
            ? """
              UPDATE relay_teams SET team_number = $number, name = $name, class_id = $group
              WHERE competition_id = $event AND id = $id RETURNING id
              """
            : "INSERT INTO relay_teams(competition_id, team_number, name, class_id) VALUES ($event, $number, $name, $group) RETURNING id",
            ("$number", number), ("$name", name), ("$group", groupId), ("$event", eventId));
        write.Transaction = transaction;
        if (teamId.HasValue)
            write.Parameters.AddWithValue("$id", teamId.Value);
        return (long?)write.ExecuteScalar() ?? throw new RegistrationException("Команди вже немає в цьому змаганні.");
    }

    private static void InsertRelayMember(SqliteConnection connection, SqliteTransaction transaction,
        long eventId, long teamId, long groupId, int leg, long participantId)
    {
        using var insert = Command(connection, """
            INSERT INTO relay_members(competition_id, team_id, leg_number, participant_id)
            SELECT $event, $team, $leg, id FROM participants
            WHERE competition_id = $event AND class_id = $group AND id = $participant
            """, ("$event", eventId), ("$team", teamId), ("$leg", leg), ("$group", groupId), ("$participant", participantId));
        insert.Transaction = transaction;
        if (insert.ExecuteNonQuery() != 1)
            throw new RegistrationException("Учасник має бути зареєстрований у групі команди.");
    }

    internal void DeleteRelayTeam(long eventId, long teamId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        EnsureActiveRelay(connection, transaction, eventId);
        using var delete = Command(connection, """
            DELETE FROM relay_teams WHERE competition_id = $event AND id = $team AND NOT EXISTS (
                SELECT 1 FROM relay_members m JOIN card_readouts r ON r.competition_id = m.competition_id
                    AND r.participant_id = m.participant_id
                WHERE m.competition_id = $event AND m.team_id = $team)
            """, ("$event", eventId), ("$team", teamId));
        delete.Transaction = transaction;
        if (delete.ExecuteNonQuery() != 1)
            throw new RegistrationException("Команду вже видалено або її учасники мають зчитки.");
        transaction.Commit();
        NotifyResultsChanged(eventId);
    }

    private static void EnsureActiveRelay(SqliteConnection connection, SqliteTransaction transaction, long eventId)
    {
        using var query = Command(connection, """
            SELECT 1 FROM relay_competitions f JOIN competitions c ON c.id = f.competition_id
            WHERE f.competition_id = $event AND c.is_trashed = 0
            """, ("$event", eventId));
        query.Transaction = transaction;
        if (query.ExecuteScalar() is not 1L)
            throw new RegistrationException("Естафета вже недоступна.");
    }
}
