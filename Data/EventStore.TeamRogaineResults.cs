using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

public sealed partial class EventStore
{
    internal TeamRogaineResult? GetTeamRogaineResult(long eventId, long teamId) =>
        GetTeamRogaineSnapshot(eventId, teamId)?.Teams.SingleOrDefault();

    internal TeamRogaineSnapshot? GetTeamRogaineSnapshot(long eventId, long? teamId = null)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        if (ReadResultsCompetition(connection, transaction, eventId) is not { IsTeamRogaine: true, Rogaine: not null } competition)
            return null;

        return ReadTeamRogaineSnapshot(connection, transaction, competition, GetStageId(connection, transaction, eventId), teamId);
    }

    private static TeamRogaineSnapshot ReadTeamRogaineSnapshot(SqliteConnection connection, SqliteTransaction transaction,
        Competition competition, long stageId, long? teamId = null)
    {
        var eventId = competition.Id;
        var teams = ReadRogaineTeams(connection, transaction, eventId, stageId, teamId);
        if (teams.Count == 0)
            return new TeamRogaineSnapshot(competition, []);

        using var start = Command(connection, "SELECT start_second FROM team_rogaine_settings WHERE competition_id = $event", ("$event", eventId));
        start.Transaction = transaction;
        var sharedStart = TeamRogaineResults.ResolveStart(competition.Date,
            start.ExecuteScalar() is long seconds ? StartDraw.Time((int)seconds) : null);
        using var course = Command(connection, """
            SELECT c.id, c.name, c.controls, c.control_names, c.length_meters, c.time_limit_minutes, sc.class_id
            FROM stage_group_courses sc JOIN course_sequences c ON c.id = sc.course_id AND c.competition_id = sc.competition_id
            WHERE sc.stage_id = $stage AND sc.competition_id = $event
            """, ("$stage", stageId), ("$event", eventId));
        course.Transaction = transaction;
        var courses = new Dictionary<long, Course>();
        using (var rows = course.ExecuteReader())
            while (rows.Read())
                courses.Add(rows.GetInt64(6), ReadCourse(rows, 0));

        var readouts = ReadLatestTeamReadouts(connection, transaction, eventId, stageId, teamId);
        var points = ReadRogainePoints(connection, transaction, eventId);
        return new TeamRogaineSnapshot(competition, teams.Select(team => TeamRogaineResults.Calculate(team,
            courses.GetValueOrDefault(team.ClassId), competition.Rogaine!, sharedStart, readouts, points)).ToArray());
    }

    private static Dictionary<long, TeamMemberReadout> ReadLatestTeamReadouts(SqliteConnection connection,
        SqliteTransaction transaction, long eventId, long stageId, long? teamId)
    {
        using var command = Command(connection, """
            SELECT m.participant_id, r.id, r.finish_at, punch.code, punch.punched_at, simulated.readout_id IS NOT NULL
            FROM rogaine_team_members m
            JOIN card_readouts r ON r.id = (
                SELECT id FROM card_readouts
                WHERE competition_id = m.competition_id AND stage_id = $stage AND participant_id = m.participant_id AND is_deleted = 0
                ORDER BY received_at DESC, id DESC LIMIT 1
            )
            LEFT JOIN card_punches punch ON punch.readout_id = r.id
            LEFT JOIN simulated_readouts simulated ON simulated.readout_id = r.id
            WHERE m.competition_id = $event AND ($team IS NULL OR m.team_id = $team)
            ORDER BY m.participant_id, punch.position
            """, ("$event", eventId), ("$stage", stageId), ("$team", teamId));
        command.Transaction = transaction;
        using var rows = command.ExecuteReader();
        var readouts = new Dictionary<long, TeamMemberReadout>();
        while (rows.Read())
        {
            var participantId = rows.GetInt64(0);
            if (!readouts.TryGetValue(participantId, out var readout))
            {
                readout = new TeamMemberReadout(rows.GetInt64(1), ReadTimestamp(rows, 2), []) { Simulated = rows.GetBoolean(5) };
                readouts.Add(participantId, readout);
            }
            if (!rows.IsDBNull(3))
                readout.Punches.Add(new CardPunch(rows.GetInt32(3), ReadTimestamp(rows, 4)));
        }
        return readouts;
    }
}
