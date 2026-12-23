using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

public sealed partial class EventStore
{
    internal TeamRogaineResult? GetTeamRogaineResult(long eventId, long teamId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        if (ReadResultsCompetition(connection, transaction, eventId) is not { IsTeamRogaine: true, Rogaine: { } rules } competition)
            return null;

        var stageId = GetStageId(connection, transaction, eventId);
        var team = ReadRogaineTeams(connection, transaction, eventId, stageId, teamId).SingleOrDefault();
        if (team is null)
            return null;

        using var start = Command(connection, "SELECT start_second FROM team_rogaine_settings WHERE competition_id = $event", ("$event", eventId));
        start.Transaction = transaction;
        var sharedStart = TeamRogaineResults.ResolveStart(competition.Date,
            start.ExecuteScalar() is long seconds ? StartDraw.Time((int)seconds) : null);
        using var course = Command(connection, """
            SELECT c.id, c.name, c.controls, c.control_names, c.length_meters, c.time_limit_minutes
            FROM stage_group_courses sc JOIN course_sequences c ON c.id = sc.course_id AND c.competition_id = sc.competition_id
            WHERE sc.stage_id = $stage AND sc.class_id = $class
            """, ("$stage", stageId), ("$class", team.ClassId));
        course.Transaction = transaction;
        Course? teamCourse;
        using (var row = course.ExecuteReader())
            teamCourse = row.Read() ? ReadCourse(row, 0) : null;

        var readouts = ReadLatestTeamReadouts(connection, transaction, eventId, stageId, teamId);
        var points = ReadRogainePoints(connection, transaction, eventId);
        return TeamRogaineResults.Calculate(team, teamCourse, rules, sharedStart, readouts, points);
    }

    private static Dictionary<long, TeamMemberReadout> ReadLatestTeamReadouts(SqliteConnection connection,
        SqliteTransaction transaction, long eventId, long stageId, long teamId)
    {
        using var command = Command(connection, """
            SELECT m.participant_id, r.id, r.finish_at, punch.code, punch.punched_at
            FROM rogaine_team_members m
            JOIN card_readouts r ON r.id = (
                SELECT id FROM card_readouts
                WHERE competition_id = m.competition_id AND stage_id = $stage AND participant_id = m.participant_id AND is_deleted = 0
                ORDER BY received_at DESC, id DESC LIMIT 1
            )
            LEFT JOIN card_punches punch ON punch.readout_id = r.id
            WHERE m.competition_id = $event AND m.team_id = $team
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
                readout = new TeamMemberReadout(rows.GetInt64(1), ReadTimestamp(rows, 2), []);
                readouts.Add(participantId, readout);
            }
            if (!rows.IsDBNull(3))
                readout.Punches.Add(new CardPunch(rows.GetInt32(3), ReadTimestamp(rows, 4)));
        }
        return readouts;
    }
}
