using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

public sealed partial class EventStore
{
    internal CardReadout WithRelayStart(long eventId, CardReadout readout)
    {
        if (readout.ParticipantId is not long participant)
            return readout;
        var leg = GetRelaySnapshot(eventId)?.Teams.SelectMany(team => team.Legs)
            .FirstOrDefault(item => item.Member?.ParticipantId == participant);
        return readout with { Start = leg?.Start };
    }

    internal RelaySnapshot? GetRelaySnapshot(long eventId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        if (ReadResultsCompetition(connection, transaction, eventId) is not { IsRelay: true } competition)
            return null;

        var stageId = GetStageId(connection, transaction, eventId);
        var groups = ReadRelayGroups(connection, transaction, eventId);
        var teams = ReadRelayTeams(connection, transaction, eventId);
        var reservations = ReadRelayCourseReservations(connection, transaction, eventId);
        var byBib = reservations.ToDictionary(row => row.Bib);
        var forkedGroups = reservations.Select(row => row.GroupId).ToHashSet();
        var courses = ReadRelayCourses(connection, transaction, eventId, stageId);
        var readouts = ReadRelayReadouts(connection, transaction, eventId, stageId);
        var byGroup = groups.ToDictionary(group => group.Id);
        var results = teams.Select(team =>
        {
            var group = byGroup[team.GroupId];
            var start = TeamRogaineResults.ResolveStart(competition.Date, group.Start);
            var missingAssignment = forkedGroups.Contains(group.Id) && !byBib.ContainsKey(team.Number);
            var courseIds = byBib.GetValueOrDefault(team.Number)?.CourseIds ?? group.CourseIds;
            return RelayResults.Calculate(team, courseIds.Select(id => missingAssignment ? null : courses.GetValueOrDefault(id)).ToArray(),
                start, readouts, missingAssignment);
        }).ToArray();

        using var simulated = Command(connection, """
            SELECT EXISTS (SELECT 1 FROM simulated_readouts s JOIN card_readouts r ON r.id = s.readout_id
                WHERE r.competition_id = $event AND r.stage_id = $stage AND r.is_deleted = 0)
            """, ("$event", eventId), ("$stage", stageId));
        simulated.Transaction = transaction;
        return new RelaySnapshot(competition, groups, results, simulated.ExecuteScalar() is 1L);
    }

    private static Dictionary<long, Course> ReadRelayCourses(SqliteConnection connection, SqliteTransaction transaction, long eventId, long stageId)
    {
        using var query = Command(connection, """
            SELECT s.id, s.name, s.controls, s.control_names, s.length_meters, s.time_limit_minutes
            FROM course_sequences s JOIN courses c ON c.id = s.id WHERE s.competition_id = $event AND c.stage_id = $stage
            """, ("$event", eventId), ("$stage", stageId));
        query.Transaction = transaction;
        using var reader = query.ExecuteReader();
        var courses = new Dictionary<long, Course>();
        while (reader.Read())
        {
            var course = ReadCourse(reader, 0);
            courses.Add(course.Id, course);
        }
        return courses;
    }

    private static Dictionary<long, RelayReadout> ReadRelayReadouts(SqliteConnection connection, SqliteTransaction transaction,
        long eventId, long stageId)
    {
        using var query = Command(connection, """
            SELECT m.participant_id, r.id, r.finish_at, p.code, p.punched_at
            FROM relay_members m
            JOIN card_readouts r ON r.id = (
                SELECT id FROM card_readouts WHERE competition_id = $event AND stage_id = $stage
                    AND participant_id = m.participant_id AND is_deleted = 0
                ORDER BY received_at DESC, id DESC LIMIT 1)
            LEFT JOIN card_punches p ON p.readout_id = r.id
            WHERE m.competition_id = $event ORDER BY m.participant_id, p.position
            """, ("$event", eventId), ("$stage", stageId));
        query.Transaction = transaction;
        using var reader = query.ExecuteReader();
        var readouts = new Dictionary<long, RelayReadout>();
        List<CardPunch> punches = [];
        while (reader.Read())
        {
            var participant = reader.GetInt64(0);
            if (!readouts.ContainsKey(participant))
            {
                punches = [];
                readouts.Add(participant, new RelayReadout(reader.GetInt64(1), ReadTimestamp(reader, 2), punches));
            }
            if (!reader.IsDBNull(3))
                punches.Add(new CardPunch(reader.GetInt32(3), ReadTimestamp(reader, 4)));
        }
        return readouts;
    }
}
