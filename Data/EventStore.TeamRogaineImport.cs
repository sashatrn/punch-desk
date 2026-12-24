using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

internal sealed record RogaineTeamImportTarget(string Name, long ClassId, long? TeamId, int? TeamNumber, bool HasReadouts);

internal sealed record RogaineTeamImportPreview(IReadOnlyList<RogaineTeamImportTarget?> Targets, int WithoutTeam);

public sealed partial class EventStore
{
    private sealed record TeamImportRow(int Index, string Name, string Group, int? Number);

    internal RogaineTeamImportPreview PreviewRogaineTeamImport(long eventId, IReadOnlyList<ParticipantRow> rows)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        var stageId = GetTeamImportStage(connection, transaction, eventId);
        var teams = ReadRogaineTeams(connection, transaction, eventId, stageId);
        return PlanRogaineTeamImport(connection, transaction, eventId, stageId, rows, teams).Preview;
    }

    internal void ImportRogaineTeamParticipants(long eventId, IReadOnlyList<ParticipantRow> rows, RogaineTeamImportPreview expected)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var stageId = GetTeamImportStage(connection, transaction, eventId);
        var teams = ReadRogaineTeams(connection, transaction, eventId, stageId);
        var (current, classIds) = PlanRogaineTeamImport(connection, transaction, eventId, stageId, rows, teams);
        if (rows.Any(row => row.Error.Length > 0))
            throw new RegistrationException("Виправте помилки перед збереженням.");
        if (!current.Targets.SequenceEqual(expected.Targets))
            throw new RegistrationException("Прив’язки до команд змінилися. Перевірте оновлений попередній перегляд.");

        var participantIds = SaveParticipants(connection, transaction, eventId, rows, update: false, classIds: classIds);
        var usedNumbers = teams.Select(team => team.Number).ToHashSet();
        usedNumbers.UnionWith(current.Targets.Select(target => target?.TeamNumber).OfType<int>());
        var nextNumber = 1;
        var assignments = current.Targets.Select((target, index) => (Target: target, ParticipantId: participantIds[index]))
            .Where(entry => entry.Target is not null).GroupBy(entry => entry.Target!);
        foreach (var assignment in assignments)
        {
            var target = assignment.Key;
            var teamId = target.TeamId ?? WriteRogaineTeam(connection, transaction, eventId, null,
                target.TeamNumber ?? NextNumber(), target.Name, target.ClassId);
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

    private static (RogaineTeamImportPreview Preview, long[] ClassIds) PlanRogaineTeamImport(SqliteConnection connection,
        SqliteTransaction transaction, long eventId, long stageId, IReadOnlyList<ParticipantRow> rows, IReadOnlyList<RogaineTeam> teams)
    {
        var classes = ReadParticipantClasses(connection, transaction, eventId);
        var groupNames = classes.ToDictionary(entry => entry.Value, entry => entry.Key);
        var targets = new RogaineTeamImportTarget?[rows.Count];
        var errors = new string?[rows.Count];
        var teamRows = new List<TeamImportRow>();
        var withoutTeam = 0;
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            var name = Clean(row.ImportTeamName);
            var number = ParseChip(row.ImportTeamNumber);
            if (number is null && !string.IsNullOrWhiteSpace(row.ImportTeamNumber))
                errors[index] = "Номер команди має бути цілим додатним числом.";
            else if (number is not null || name.Length > 0)
                teamRows.Add(new TeamImportRow(index, name, Clean(row.ClassName), number));
            else
                withoutTeam++;
        }

        var courseGroups = ReadIds("""
            SELECT class_id FROM stage_group_courses WHERE competition_id = $event AND stage_id = $stage
            """);
        var teamsWithReadouts = ReadIds("""
            SELECT DISTINCT member.team_id FROM rogaine_team_members member
            JOIN card_readouts r ON r.competition_id = member.competition_id AND r.participant_id = member.participant_id
            WHERE member.competition_id = $event AND r.stage_id = $stage AND r.is_deleted = 0
            """);
        var teamsByName = teams.ToLookup(team => Clean(team.Name), StringComparer.OrdinalIgnoreCase);
        var teamsByNumber = teams.ToDictionary(team => team.Number);
        var numbered = teamRows.Where(entry => entry.Number.HasValue).ToLookup(entry => entry.Number!.Value);
        var numbersByName = numbered.SelectMany(entries => entries
            .Select(entry => entry.Name).Append(teamsByNumber.GetValueOrDefault(entries.Key)?.Name ?? "")
            .Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(name => (Name: name, Number: entries.Key)))
            .ToLookup(entry => entry.Name, entry => entry.Number, StringComparer.OrdinalIgnoreCase);
        var associated = new List<TeamImportRow>(teamRows.Count);
        foreach (var entry in teamRows)
        {
            if (entry.Number.HasValue)
            {
                associated.Add(entry);
                continue;
            }
            var candidates = numbersByName[entry.Name].Where(number => MatchesGroup(number, entry.Group)).Take(2).ToArray();
            if (candidates.Length > 1)
                errors[entry.Index] = $"Вкажіть номер команди «{entry.Name}». У вставлених рядках є кілька таких команд.";
            else
                associated.Add(candidates.Length == 1 ? entry with { Number = candidates[0] } : entry);
        }

        foreach (var entries in associated.Where(entry => entry.Number.HasValue).GroupBy(entry => entry.Number!.Value))
            Resolve(entries.ToArray(), entries.Key);
        foreach (var entries in associated.Where(entry => !entry.Number.HasValue).GroupBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase))
            Resolve(entries.ToArray(), number: null);

        var classIds = ValidateRows(connection, transaction, eventId, rows, classes,
            targets.Select(target => target?.ClassId).ToArray());
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            if (errors[index] is { } error)
                row.Error = row.Error.Length == 0 ? error : $"{row.Error} · {error}";
            row.TeamImportStatus = targets[index] is { } target ? Describe(target, row)
                : string.IsNullOrWhiteSpace(row.ImportTeamName) && string.IsNullOrWhiteSpace(row.ImportTeamNumber) ? "Без команди" : "";
        }
        return (new RogaineTeamImportPreview(targets, withoutTeam), classIds);

        bool MatchesGroup(int number, string group)
        {
            if (group.Length == 0)
                return true;
            if (teamsByNumber.TryGetValue(number, out var existing))
                return SameName(existing.ClassName, group);
            return numbered[number].All(member => member.Group.Length == 0) ||
                numbered[number].Any(member => SameName(member.Group, group));
        }

        void Resolve(TeamImportRow[] entries, int? number)
        {
            var names = entries.Select(entry => entry.Name).Where(name => name.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var existing = number is int teamNumber ? teamsByNumber.GetValueOrDefault(teamNumber) : null;
            if (names.Length > 1)
            {
                Reject($"Номер команди {number} вказано з різними назвами.");
                return;
            }
            if (existing is not null && names.Length == 1 && !SameName(names[0], existing.Name))
            {
                Reject($"Номер {number} належить команді «{existing.Name}». Уточніть назву або номер.");
                return;
            }
            var name = existing?.Name ?? names.FirstOrDefault();
            if (name is null)
            {
                Reject($"Вкажіть назву нової команди № {number}.");
                return;
            }

            var classId = existing?.ClassId;
            if (existing is null)
            {
                var groups = entries.Select(entry => entry.Group).Where(group => group.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (groups.Length > 1)
                {
                    Reject($"Команду «{name}» вказано для різних груп. Узгодьте групу або назву.");
                    return;
                }
                if (groups.Length == 1)
                {
                    if (!classes.TryGetValue(groups[0], out var selectedClass))
                    {
                        Reject($"Виберіть наявну групу для команди «{name}».");
                        return;
                    }
                    classId = selectedClass;
                }
                if (number is null)
                {
                    var matches = teamsByName[name].Where(team => classId is null || team.ClassId == classId).ToArray();
                    if (matches.Length > 1)
                    {
                        var numbers = string.Join(", ", matches.Select(team => $"№ {team.Number}"));
                        Reject($"Є кілька команд «{name}» ({numbers}). Вкажіть номер команди.");
                        return;
                    }
                    existing = matches.SingleOrDefault();
                    classId ??= existing?.ClassId;
                }
            }

            if (classId is not long groupId || !courseGroups.Contains(groupId))
            {
                Reject($"Вкажіть групу з дистанцією хоча б в одному рядку команди «{name}».");
                return;
            }
            var target = new RogaineTeamImportTarget(existing?.Name ?? name, groupId, existing?.Id, existing?.Number ?? number,
                existing is not null && teamsWithReadouts.Contains(existing.Id));
            foreach (var entry in entries)
                targets[entry.Index] = target;

            void Reject(string message)
            {
                foreach (var entry in entries)
                    errors[entry.Index] = message;
            }
        }

        string Describe(RogaineTeamImportTarget target, ParticipantRow row)
        {
            var status = target.TeamId.HasValue ? $"До наявної команди № {target.TeamNumber}"
                : target.TeamNumber is int number ? $"Нова команда № {number}" : "Нова команда";
            if (!SameName(Clean(row.ClassName), groupNames[target.ClassId]))
                status += $" · група «{groupNames[target.ClassId]}»";
            return target.HasReadouts ? status + " · результат буде перераховано" : status;
        }

        static bool SameName(string left, string right) => StringComparer.OrdinalIgnoreCase.Equals(left, right);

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
