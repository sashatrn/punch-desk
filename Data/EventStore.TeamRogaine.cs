using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

internal sealed record RogaineTeamMember(long ParticipantId, string Name);

internal sealed record RogaineTeam(long Id, int Number, string Name, long ClassId, string ClassName, string CourseName,
    IReadOnlyList<RogaineTeamMember> Members)
{
    public string MemberNames => string.Join(", ", Members.Select(member => member.Name));
    public int MemberCount => Members.Count;
}

public sealed partial class EventStore
{
    private static void InitializeTeamRogaine(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = Command(connection, """
            CREATE UNIQUE INDEX IF NOT EXISTS participants_by_competition_and_id ON participants(competition_id, id);
            CREATE TABLE IF NOT EXISTS team_rogaine_settings (
                competition_id INTEGER PRIMARY KEY REFERENCES rogaine_rules(competition_id) ON DELETE CASCADE,
                start_second INTEGER CHECK(start_second >= 0 AND start_second < 86400)
            );
            CREATE TABLE IF NOT EXISTS rogaine_teams (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                competition_id INTEGER NOT NULL REFERENCES team_rogaine_settings(competition_id) ON DELETE CASCADE,
                number INTEGER NOT NULL CHECK(number > 0), name TEXT NOT NULL, class_id INTEGER NOT NULL,
                UNIQUE(competition_id, number), UNIQUE(competition_id, id),
                FOREIGN KEY(competition_id, class_id) REFERENCES race_classes(competition_id, id)
            );
            CREATE TABLE IF NOT EXISTS rogaine_team_members (
                competition_id INTEGER NOT NULL, team_id INTEGER NOT NULL, participant_id INTEGER NOT NULL,
                PRIMARY KEY(competition_id, participant_id),
                FOREIGN KEY(competition_id, team_id) REFERENCES rogaine_teams(competition_id, id) ON DELETE CASCADE,
                FOREIGN KEY(competition_id, participant_id) REFERENCES participants(competition_id, id)
            );
            CREATE INDEX IF NOT EXISTS rogaine_team_members_by_team ON rogaine_team_members(competition_id, team_id);
            """);
        command.Transaction = transaction;
        command.ExecuteNonQuery();
    }

    private static void InsertTeamRogaineSettings(SqliteConnection connection, SqliteTransaction transaction, long eventId)
    {
        using var command = Command(connection, "INSERT INTO team_rogaine_settings(competition_id) VALUES ($event)", ("$event", eventId));
        command.Transaction = transaction;
        command.ExecuteNonQuery();
    }

    internal TimeOnly? GetTeamRogaineStart(long eventId) => Read("""
        SELECT start_second FROM team_rogaine_settings WHERE competition_id = $event
        """, row => row.IsDBNull(0) ? (TimeOnly?)null : StartDraw.Time(row.GetInt32(0)), ("$event", eventId)).SingleOrDefault();

    internal void SetTeamRogaineStart(long eventId, TimeOnly? start)
    {
        using var connection = Open();
        using var command = Command(connection, """
            UPDATE team_rogaine_settings SET start_second = $start
            WHERE competition_id = $event AND EXISTS (SELECT 1 FROM competitions WHERE id = $event AND is_trashed = 0)
            """, ("$event", eventId), ("$start", start is { } time ? StartDraw.Seconds(time) : (int?)null));
        if (command.ExecuteNonQuery() != 1)
            throw new RegistrationException("Командний рогейн уже недоступний.");
        NotifyResultsChanged(eventId);
    }

    internal IReadOnlyList<RogaineTeam> GetRogaineTeams(long eventId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        if (ReadResultsCompetition(connection, transaction, eventId)?.IsTeamRogaine != true)
            return [];
        return ReadRogaineTeams(connection, transaction, eventId, GetStageId(connection, transaction, eventId));
    }

    private static IReadOnlyList<RogaineTeam> ReadRogaineTeams(SqliteConnection connection, SqliteTransaction transaction,
        long eventId, long stageId, long? teamId = null)
    {
        using var command = Command(connection, """
            SELECT t.id, t.number, t.name, g.id, g.name, COALESCE(c.name, '—'), p.id, p.family_name || ' ' || p.given_name
            FROM rogaine_teams t
            JOIN race_classes g ON g.id = t.class_id AND g.competition_id = t.competition_id
            LEFT JOIN stage_group_courses sc ON sc.class_id = g.id AND sc.stage_id = $stage
            LEFT JOIN courses c ON c.id = sc.course_id
            JOIN rogaine_team_members m ON m.team_id = t.id AND m.competition_id = t.competition_id
            JOIN participants p ON p.id = m.participant_id AND p.competition_id = t.competition_id
            WHERE t.competition_id = $event AND ($team IS NULL OR t.id = $team)
            ORDER BY t.number, p.family_name COLLATE UNICODE_NOCASE, p.given_name COLLATE UNICODE_NOCASE, p.id
            """, ("$event", eventId), ("$stage", stageId), ("$team", teamId));
        command.Transaction = transaction;
        using var rows = command.ExecuteReader();
        var teams = new List<RogaineTeam>();
        RogaineTeam? team = null;
        List<RogaineTeamMember> members = [];
        while (rows.Read())
        {
            var id = rows.GetInt64(0);
            if (team?.Id != id)
            {
                members = [];
                team = new RogaineTeam(id, rows.GetInt32(1), rows.GetString(2), rows.GetInt64(3), rows.GetString(4), rows.GetString(5), members);
                teams.Add(team);
            }
            members.Add(new RogaineTeamMember(rows.GetInt64(6), rows.GetString(7)));
        }
        return teams;
    }

    internal long SaveRogaineTeam(long eventId, long? teamId, int number, string? name, long classId, IReadOnlyList<long> memberIds)
    {
        name = Required(name ?? "", "Введіть назву команди.");
        if (number <= 0)
            throw new RegistrationException("Введіть цілий додатний номер команди.");
        if (memberIds.Count == 0 || memberIds.Distinct().Count() != memberIds.Count)
            throw new RegistrationException("Виберіть одного або більше різних учасників.");

        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using (var group = Command(connection, """
            SELECT 1 FROM team_rogaine_settings settings
            JOIN competitions c ON c.id = settings.competition_id AND c.is_trashed = 0
            JOIN stage_group_courses sc ON sc.competition_id = c.id AND sc.stage_id = $stage AND sc.class_id = $class
            WHERE settings.competition_id = $event
            """, ("$event", eventId), ("$stage", GetStageId(connection, transaction, eventId)), ("$class", classId)))
        {
            group.Transaction = transaction;
            if (group.ExecuteScalar() is not 1L)
                throw new RegistrationException("Виберіть групу з дистанцією в цьому командному рогейні.");
        }

        ValidateRogaineTeamMembers(connection, transaction, eventId, teamId, memberIds);
        var id = WriteRogaineTeam(connection, transaction, eventId, teamId, number, name, classId);
        using var clear = Command(connection, "DELETE FROM rogaine_team_members WHERE competition_id = $event AND team_id = $team",
            ("$event", eventId), ("$team", id));
        clear.Transaction = transaction;
        clear.ExecuteNonQuery();
        AddRogaineTeamMembers(connection, transaction, eventId, id, memberIds);
        transaction.Commit();
        NotifyResultsChanged(eventId);
        return id;
    }

    private static long WriteRogaineTeam(SqliteConnection connection, SqliteTransaction transaction, long eventId,
        long? teamId, int number, string name, long classId)
    {
        using var save = Command(connection, teamId is null ? """
            INSERT INTO rogaine_teams(competition_id, number, name, class_id) VALUES ($event, $number, $name, $class) RETURNING id
            """ : """
            UPDATE rogaine_teams SET number = $number, name = $name, class_id = $class
            WHERE competition_id = $event AND id = $team RETURNING id
            """, ("$event", eventId), ("$team", teamId), ("$number", number), ("$name", name), ("$class", classId));
        save.Transaction = transaction;
        try
        {
            return (long?)save.ExecuteScalar() ?? throw new RegistrationException("Команди вже немає в цьому змаганні.");
        }
        catch (SqliteException error) when (error.SqliteExtendedErrorCode == UniqueConstraint)
        {
            throw new RegistrationException($"Команда з номером {number} уже є.");
        }
    }

    private static void AddRogaineTeamMembers(SqliteConnection connection, SqliteTransaction transaction, long eventId,
        long teamId, IEnumerable<long> memberIds)
    {
        using var add = Command(connection, """
            INSERT INTO rogaine_team_members(competition_id, team_id, participant_id) VALUES ($event, $team, $participant)
            """, ("$event", eventId), ("$team", teamId));
        add.Transaction = transaction;
        var participant = add.Parameters.Add("$participant", SqliteType.Integer);
        foreach (var memberId in memberIds)
        {
            participant.Value = memberId;
            add.ExecuteNonQuery();
        }
    }

    private static void ValidateRogaineTeamMembers(SqliteConnection connection, SqliteTransaction transaction, long eventId,
        long? teamId, IReadOnlyList<long> memberIds)
    {
        using var command = Command(connection, """
            SELECT p.id, p.family_name || ' ' || p.given_name, t.name
            FROM participants p LEFT JOIN rogaine_team_members m ON m.competition_id = p.competition_id AND m.participant_id = p.id
            LEFT JOIN rogaine_teams t ON t.id = m.team_id AND t.id IS NOT $team
            WHERE p.competition_id = $event AND p.is_archived = 0
            """, ("$event", eventId), ("$team", teamId));
        command.Transaction = transaction;
        using var rows = command.ExecuteReader();
        var participants = new Dictionary<long, (string Name, string? Team)>();
        while (rows.Read())
            participants.Add(rows.GetInt64(0), (rows.GetString(1), rows.IsDBNull(2) ? null : rows.GetString(2)));
        foreach (var memberId in memberIds)
        {
            if (!participants.TryGetValue(memberId, out var participant))
                throw new RegistrationException("Один із вибраних учасників уже відсутній у списку цього змагання.");
            if (participant.Team is { } team)
                throw new RegistrationException($"«{participant.Name}» уже в команді «{team}».");
        }
    }

    internal void DeleteRogaineTeam(long eventId, long teamId)
    {
        using var connection = Open();
        using var command = Command(connection, """
            DELETE FROM rogaine_teams WHERE competition_id = $event AND id = $team
                AND EXISTS (SELECT 1 FROM competitions WHERE id = $event AND is_trashed = 0)
            """, ("$event", eventId), ("$team", teamId));
        if (command.ExecuteNonQuery() != 1)
            throw new RegistrationException("Команди вже немає в цьому змаганні.");
        NotifyResultsChanged(eventId);
    }
}
