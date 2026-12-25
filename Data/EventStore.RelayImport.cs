using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

internal sealed record RelayImportEntry(long? TeamId, int Number, string Team, long GroupId, int Leg);

public sealed partial class EventStore
{
    internal IReadOnlyList<RelayImportEntry?> PreviewRelayImport(long eventId, IReadOnlyList<ParticipantRow> rows)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        return PlanRelayImport(connection, transaction, eventId, rows);
    }

    internal void ImportRelayParticipants(long eventId, IReadOnlyList<ParticipantRow> rows, IReadOnlyList<RelayImportEntry?> expected)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var entries = PlanRelayImport(connection, transaction, eventId, rows);
        if (!entries.SequenceEqual(expected))
            throw new RegistrationException("Команди або етапи змінилися. Перевірте попередній перегляд і повторіть імпорт.");
        if (rows.Any(row => row.Error.Length > 0))
            throw new RegistrationException("Виправте помилки у складі й етапах перед імпортом.");
        var classes = ValidateRows(connection, transaction, eventId, rows, teamClasses: entries.Select(entry => entry?.GroupId).ToArray());
        var ids = SaveParticipants(connection, transaction, eventId, rows, update: false, classIds: classes);
        foreach (var group in entries.Select((entry, index) => (Entry: entry, Index: index)).Where(row => row.Entry is not null)
                     .GroupBy(row => row.Entry!.Number))
        {
            var entry = group.First().Entry!;
            var teamId = entry.TeamId ?? WriteRelayTeam(connection, transaction, eventId, null, entry.Number, entry.Team, entry.GroupId);
            foreach (var row in group)
                InsertRelayMember(connection, transaction, eventId, teamId, entry.GroupId, row.Entry!.Leg, ids[row.Index]);
        }
        transaction.Commit();
        NotifyResultsChanged(eventId);
    }

    private static RelayImportEntry?[] PlanRelayImport(SqliteConnection connection, SqliteTransaction transaction,
        long eventId, IReadOnlyList<ParticipantRow> rows)
    {
        EnsureActiveRelay(connection, transaction, eventId);
        var teams = ReadRelayTeams(connection, transaction, eventId);
        var groups = ReadRelayGroups(connection, transaction, eventId);
        var reservations = ReadRelayCourseReservations(connection, transaction, eventId).ToDictionary(row => row.Bib);
        var groupNames = groups.ToDictionary(group => group.Name, StringComparer.OrdinalIgnoreCase);
        var planned = new RelayImportEntry?[rows.Count];
        var errors = new string?[rows.Count];
        var teamRows = rows.Select((row, index) => (Row: row, Index: index))
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Row.ImportTeamName) ||
                !string.IsNullOrWhiteSpace(entry.Row.ImportTeamNumber) || !string.IsNullOrWhiteSpace(entry.Row.ImportRelayLeg)).ToArray();
        var reserved = teams.Select(team => team.Number).Concat(teamRows.Select(entry => ParsePositiveNumber(entry.Row.ImportTeamNumber)).OfType<int>()).ToHashSet();
        var occupied = teams.SelectMany(team => team.Members.Select(member => (team.Number, member.Leg))).ToHashSet();
        var explicitGroups = teamRows.Where(entry => ParsePositiveNumber(entry.Row.ImportTeamNumber).HasValue)
            .ToLookup(entry => Clean(entry.Row.ImportTeamName), entry => ParsePositiveNumber(entry.Row.ImportTeamNumber)!.Value, StringComparer.OrdinalIgnoreCase);
        var namedGroups = teamRows.Where(entry => Clean(entry.Row.ClassName).Length > 0)
            .ToLookup(entry => Clean(entry.Row.ImportTeamName), entry => Clean(entry.Row.ClassName), StringComparer.OrdinalIgnoreCase);
        foreach (var block in teamRows.GroupBy(entry => Key(entry.Row), StringComparer.OrdinalIgnoreCase))
        {
            var items = block.ToArray();
            var names = items.Select(entry => Clean(entry.Row.ImportTeamName)).Where(name => name.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var classes = items.Select(entry => Clean(entry.Row.ClassName)).Where(name => name.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var numberText = items.Select(entry => Clean(entry.Row.ImportTeamNumber)).FirstOrDefault(value => value.Length > 0);
            var number = numberText is null && block.Key.StartsWith('#')
                ? ParsePositiveNumber(block.Key[1..]) : ParsePositiveNumber(numberText);
            if ((numberText is not null && number is null) || names.Length > 1 || classes.Length > 1)
            {
                Reject("У рядках однієї команди має збігатися назва й група, а номер має бути додатним числом.");
                continue;
            }

            var name = names.SingleOrDefault();
            var className = classes.SingleOrDefault();
            var selectedGroup = className is null ? null : groupNames.GetValueOrDefault(className);
            if (className is not null && selectedGroup is null)
            {
                Reject("Виберіть наявну групу естафети.");
                continue;
            }
            var matches = teams.Where(team => number.HasValue ? team.Number == number :
                string.Equals(team.Name, name, StringComparison.OrdinalIgnoreCase) &&
                (selectedGroup is null || selectedGroup.Id == team.GroupId)).ToArray();
            if (matches.Length > 1)
            {
                Reject("Є кілька команд із цією назвою. Вкажіть номер команди.");
                continue;
            }
            var existing = matches.SingleOrDefault();
            if (existing is not null && ((name is not null && !string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase)) ||
                (selectedGroup is not null && existing.GroupId != selectedGroup.Id)))
            {
                Reject("Назва або група не збігається з наявною командою.");
                continue;
            }
            var importedBib = existing?.Number ?? number;
            var reservation = importedBib is int requested ? reservations.GetValueOrDefault(requested) : null;
            var group = selectedGroup ?? groups.SingleOrDefault(candidate => candidate.Id == (existing?.GroupId ?? reservation?.GroupId));
            name ??= existing?.Name;
            if (name is null || group is not { LegCount: >= 2 })
            {
                Reject("Вкажіть назву команди і групу з налаштованими етапами.");
                continue;
            }
            if (reservation is not null && reservation.GroupId != group.Id)
            {
                Reject($"Номер команди {reservation.Bib} зарезервовано для іншої групи.");
                continue;
            }
            if (!number.HasValue && existing is null)
            {
                number = reservations.Values.Where(item => item.GroupId == group.Id && !reserved.Contains(item.Bib))
                    .Select(item => (int?)item.Bib).Min();
                if (number is null)
                {
                    var next = 1;
                    while (reserved.Contains(next) || reservations.ContainsKey(next))
                        next++;
                    number = next;
                }
                reserved.Add(number.Value);
            }
            var bib = existing?.Number ?? number!.Value;
            foreach (var item in items)
            {
                var leg = ParsePositiveNumber(item.Row.ImportRelayLeg);
                if (leg is null || leg > group.LegCount)
                    errors[item.Index] = $"Вкажіть етап від 1 до {group.LegCount}.";
                else if (!occupied.Add((bib, leg.Value)))
                    errors[item.Index] = $"Етап {leg} команди № {bib} уже зайнятий.";
                else
                    planned[item.Index] = new RelayImportEntry(existing?.Id, bib, name, group.Id, leg.Value);
            }

            void Reject(string error)
            {
                foreach (var item in items)
                    errors[item.Index] = error;
            }
        }
        ValidateRows(connection, transaction, eventId, rows, teamClasses: planned.Select(entry => entry?.GroupId).ToArray());
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            if (errors[index] is { } error)
                row.Error = error;
            row.TeamImportStatus = planned[index] is { } entry
                ? $"{(entry.TeamId is null ? "Нова команда" : "Наявна команда")} № {entry.Number} · етап {entry.Leg}" : "";
        }
        return planned;

        string Key(ParticipantRow row)
        {
            var name = Clean(row.ImportTeamName);
            var number = Clean(row.ImportTeamNumber);
            if (number.Length > 0)
                return "#" + (ParsePositiveNumber(number)?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? number);
            var explicitNumbers = explicitGroups[name].Distinct().ToArray();
            if (explicitNumbers.Length == 1)
                return $"#{explicitNumbers[0]}";
            var group = Clean(row.ClassName);
            var candidates = namedGroups[name].Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            return $"{name}\t{(group.Length == 0 && candidates.Length == 1 ? candidates[0] : group)}";
        }
    }
}
