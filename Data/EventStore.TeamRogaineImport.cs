using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

internal sealed record RogaineTeamImportTarget(string Name, long ClassId, long? TeamId, int? TeamNumber, bool HasReadouts);

internal sealed record RogaineTeamImportPreview(IReadOnlyList<RogaineTeamImportTarget?> Targets, int WithoutTeam);

public sealed partial class EventStore
{
    internal RogaineTeamImportPreview PreviewRogaineTeamImport(long eventId, IReadOnlyList<ParticipantRow> rows)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        var stageId = GetTeamImportStage(connection, transaction, eventId);
        var classes = ValidateRows(connection, transaction, eventId, rows);
        var teams = ReadRogaineTeams(connection, transaction, eventId, stageId);
        return PlanRogaineTeamImport(connection, transaction, eventId, stageId, rows, classes, teams);
    }

    internal void ImportRogaineTeamParticipants(long eventId, IReadOnlyList<ParticipantRow> rows, RogaineTeamImportPreview expected)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var stageId = GetTeamImportStage(connection, transaction, eventId);
        var classes = ValidateRows(connection, transaction, eventId, rows);
        var teams = ReadRogaineTeams(connection, transaction, eventId, stageId);
        var current = PlanRogaineTeamImport(connection, transaction, eventId, stageId, rows, classes, teams);
        if (rows.Any(row => row.Error.Length > 0))
            throw new RegistrationException("Виправте помилки перед збереженням.");
        if (!current.Targets.SequenceEqual(expected.Targets))
            throw new RegistrationException("Прив’язки до команд змінилися. Перевірте оновлений попередній перегляд.");

        var participantIds = SaveParticipants(connection, transaction, eventId, rows, update: false, classes: classes);
        var usedNumbers = teams.Select(team => team.Number).ToHashSet();
        var nextNumber = 1;
        var assignments = current.Targets.Select((target, index) => (Target: target, ParticipantId: participantIds[index]))
            .Where(entry => entry.Target is not null).GroupBy(entry => entry.Target!);
        foreach (var assignment in assignments)
        {
            var target = assignment.Key;
            var teamId = target.TeamId ?? WriteRogaineTeam(connection, transaction, eventId, null, NextNumber(), target.Name, target.ClassId);
            AddRogaineTeamMembers(connection, transaction, eventId, teamId, assignment.Select(entry => entry.ParticipantId));
        }
        transaction.Commit();
        NotifyResultsChanged(eventId);

        int NextNumber()
        {
            while (!usedNumbers.Add(nextNumber))
                nextNumber++;
            return nextNumber;
        }
    }

    private long GetTeamImportStage(SqliteConnection connection, SqliteTransaction transaction, long eventId) =>
        ReadResultsCompetition(connection, transaction, eventId)?.IsTeamRogaine == true
            ? GetStageId(connection, transaction, eventId)
            : throw new RegistrationException("Командний рогейн уже недоступний.");

    private static RogaineTeamImportPreview PlanRogaineTeamImport(SqliteConnection connection, SqliteTransaction transaction,
        long eventId, long stageId, IReadOnlyList<ParticipantRow> rows, IReadOnlyDictionary<string, long> classes,
        IReadOnlyList<RogaineTeam> teams)
    {
        var targets = new RogaineTeamImportTarget?[rows.Count];
        var named = rows.Select((row, index) => (Row: row, Index: index, Name: Clean(row.ImportTeamName)))
            .Where(entry => entry.Name.Length > 0).ToArray();
        foreach (var row in rows)
            row.TeamImportStatus = string.IsNullOrWhiteSpace(row.ImportTeamName) ? "Без команди" : "";
        if (named.Length == 0)
            return new RogaineTeamImportPreview(targets, rows.Count);

        var courseGroups = ReadIds("""
            SELECT class_id FROM stage_group_courses WHERE competition_id = $event AND stage_id = $stage
            """);
        var teamsWithReadouts = ReadIds("""
            SELECT DISTINCT member.team_id FROM rogaine_team_members member
            JOIN card_readouts r ON r.competition_id = member.competition_id AND r.participant_id = member.participant_id
            WHERE member.competition_id = $event AND r.stage_id = $stage AND r.is_deleted = 0
            """);
        var teamsByName = teams.ToLookup(team => Clean(team.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var entries in named.GroupBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase))
        {
            var groupNames = entries.Select(entry => Clean(entry.Row.ClassName)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (groupNames.Length > 1)
            {
                AddError($"Команду «{entries.Key}» вказано для різних груп. Узгодьте групу або назву.");
                continue;
            }
            if (!classes.TryGetValue(groupNames[0], out var classId))
                continue;
            if (!courseGroups.Contains(classId))
            {
                AddError("Виберіть для команди групу з дистанцією.");
                continue;
            }

            var matches = teamsByName[entries.Key].Where(team => team.ClassId == classId).ToArray();
            if (matches.Length > 1)
            {
                var numbers = string.Join(", ", matches.Select(team => $"№ {team.Number}"));
                AddError($"У групі є кілька команд «{entries.Key}» ({numbers}). Уточніть назви в розділі «Команди».");
                continue;
            }

            var existing = matches.SingleOrDefault();
            var target = new RogaineTeamImportTarget(existing?.Name ?? entries.Key, classId, existing?.Id, existing?.Number,
                existing is not null && teamsWithReadouts.Contains(existing.Id));
            var status = target.TeamNumber is int number ? $"До наявної команди № {number}" : "Нова команда";
            if (target.HasReadouts)
                status += " · результат буде перераховано";
            foreach (var entry in entries)
            {
                targets[entry.Index] = target;
                entry.Row.TeamImportStatus = status;
            }

            void AddError(string message)
            {
                foreach (var entry in entries)
                    entry.Row.Error = entry.Row.Error.Length == 0 ? message : $"{entry.Row.Error} · {message}";
            }
        }
        return new RogaineTeamImportPreview(targets, rows.Count - named.Length);

        HashSet<long> ReadIds(string sql)
        {
            using var command = Command(connection, sql, ("$event", eventId), ("$stage", stageId));
            command.Transaction = transaction;
            using var reader = command.ExecuteReader();
            var ids = new HashSet<long>();
            while (reader.Read())
                ids.Add(reader.GetInt64(0));
            return ids;
        }
    }
}
