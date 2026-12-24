using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;

namespace PunchDesk.Data;

internal sealed record ScoringLibraryEntry(ScoringRule Rule, int Revision, bool BuiltIn = false);

public sealed partial class EventStore
{
    private static readonly MemoryCache ScoringCache = new(new MemoryCacheOptions { SizeLimit = 64 });

    private static void InitializeScoringRules(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var schema = Command(connection, """
            CREATE TABLE IF NOT EXISTS scoring_library (
                rule_id TEXT NOT NULL, revision INTEGER NOT NULL, source TEXT NOT NULL,
                PRIMARY KEY (rule_id, revision)
            );
            CREATE TABLE IF NOT EXISTS competition_scoring_rules (
                competition_id INTEGER PRIMARY KEY REFERENCES competitions(id) ON DELETE CASCADE,
                individual TEXT, team TEXT
            );
            CREATE TABLE IF NOT EXISTS scoring_class_categories (
                class_id INTEGER NOT NULL REFERENCES race_classes(id) ON DELETE CASCADE,
                rule_id TEXT NOT NULL, category_id TEXT NOT NULL,
                PRIMARY KEY (class_id, rule_id)
            );
            """);
        schema.Transaction = transaction;
        schema.ExecuteNonQuery();
    }

    private static ScoringRule DecodeRule(string source) => ScoringCache.GetOrCreate(source, entry =>
    {
        entry.Size = 1;
        return ScoringToml.Parse(source);
    })!;

    internal IReadOnlyList<ScoringLibraryEntry> GetScoringLibrary()
    {
        using var connection = Open();
        using var command = Command(connection, """
            SELECT a.source, a.revision FROM scoring_library a
            WHERE a.revision = (SELECT MAX(b.revision) FROM scoring_library b WHERE b.rule_id = a.rule_id)
            ORDER BY a.rule_id
            """);
        using var rows = command.ExecuteReader();
        var library = BuiltInScoringRules.All.Select(rule => new ScoringLibraryEntry(rule, 1, BuiltIn: true)).ToList();
        while (rows.Read())
            library.Add(new ScoringLibraryEntry(DecodeRule(rows.GetString(0)), rows.GetInt32(1)));
        return library;
    }

    internal ScoringLibraryEntry SaveScoringRule(string source, ScoringLibraryEntry? editing = null)
    {
        var rule = DecodeRule(source);
        if (BuiltInScoringRules.Contains(rule.Id))
            throw new RegistrationException("Створіть копію вбудованого правила.");
        if (editing is not null && (editing.Rule.Id != rule.Id || editing.Rule.Type != rule.Type
            || (editing.Rule.Rogaine is null) != (rule.Rogaine is null)))
            throw new RegistrationException("Для зміни ідентифікатора, типу або формату створіть нове правило.");

        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var revision = Command(connection,
            "SELECT COALESCE(MAX(revision), 0) FROM scoring_library WHERE rule_id = $id", ("$id", rule.Id));
        revision.Transaction = transaction;
        var last = Convert.ToInt32(revision.ExecuteScalar());
        if (last != (editing?.Revision ?? 0))
            throw new RegistrationException(last == 0 ? "Правило вже недоступне." :
                "Правило з цим ідентифікатором уже є або змінилося. Відкрийте його знову або створіть копію.");
        if (editing?.Rule.Source == source)
            return editing;

        using var insert = Command(connection, """
            INSERT INTO scoring_library(rule_id, revision, source) VALUES ($id, $revision, $source)
            """, ("$id", rule.Id), ("$revision", last + 1), ("$source", source));
        insert.Transaction = transaction;
        insert.ExecuteNonQuery();
        transaction.Commit();
        return new ScoringLibraryEntry(rule, last + 1);
    }

    private static AppliedScoringRules? ReadAppliedScoringRules(SqliteConnection connection, SqliteTransaction transaction, long eventId)
    {
        using var rule = Command(connection, """
            SELECT individual, team FROM competition_scoring_rules WHERE competition_id = $event
            """, ("$event", eventId));
        rule.Transaction = transaction;
        using var row = rule.ExecuteReader();
        return row.Read() ? new AppliedScoringRules(row.IsDBNull(0) ? null : DecodeRule(row.GetString(0)),
            row.IsDBNull(1) ? null : DecodeRule(row.GetString(1))) : null;
    }

    internal AppliedScoringRules? GetAppliedScoringRules(long eventId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadAppliedScoringRules(connection, transaction, eventId);
    }

    internal static void ValidateScoringSelection(AppliedScoringRules rules)
    {
        if (rules.Individual is { Individual: null } || rules.Team is { Team: null })
            throw new RegistrationException("Виберіть правила відповідних типів.");
        if (rules.Team is not null && rules.Individual is null)
            throw new RegistrationException("Для командного заліку виберіть правило індивідуальних балів.");
    }

    internal void ApplyScoringRules(long eventId, AppliedScoringRules rules)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        WriteAppliedScoringRules(connection, transaction, eventId, rules);
        transaction.Commit();
        NotifyResultsChanged(eventId);
    }

    private static void WriteAppliedScoringRules(SqliteConnection connection, SqliteTransaction transaction, long eventId,
        AppliedScoringRules rules)
    {
        ValidateScoringSelection(rules);
        if (ReadResultsCompetition(connection, transaction, eventId) is not { Rogaine: null } competition)
            throw new RegistrationException("Правила балів застосовуються до класичних змагань.");

        foreach (var stage in ReadOverallResultsSettings(connection, transaction, eventId).Stages.Select(entry => entry.Stage))
        {
            var report = ReadStageResults(connection, transaction, competition with { Rules = rules }, stage.Id);
            if (report.ScoringError is { } error)
                throw new RegistrationException($"{stage.Name} · {error}");
        }

        using var save = Command(connection, """
            INSERT INTO competition_scoring_rules(competition_id, individual, team) VALUES ($id, $individual, $team)
            ON CONFLICT(competition_id) DO UPDATE SET individual = excluded.individual, team = excluded.team
            """, ("$id", eventId), ("$individual", rules.Individual?.Source), ("$team", rules.Team?.Source));
        save.Transaction = transaction;
        save.ExecuteNonQuery();
    }

    internal (ResultSnapshot Before, ResultSnapshot After)? CompareScoring(long eventId, AppliedScoringRules proposed)
    {
        ValidateScoringSelection(proposed);
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        if (ReadResultsCompetition(connection, transaction, eventId) is not { Rogaine: null } competition)
            return null;

        var stage = GetStageId(connection, transaction, eventId);
        var readouts = ReadStageReadouts(connection, transaction, competition, stage);
        var current = IndividualResults.Build(competition, readouts);
        var proposedCompetition = competition with { Rules = proposed };
        var proposedReadouts = competition.Rules?.Team?.Id == proposed.Team?.Id ? readouts
            : ReadStageReadouts(connection, transaction, proposedCompetition, stage);
        return (current, IndividualResults.Build(proposedCompetition, proposedReadouts));
    }

    internal IReadOnlyDictionary<long, string> GetScoringCategories(long eventId, string ruleId)
    {
        using var connection = Open();
        using var command = Command(connection, """
            SELECT a.class_id, a.category_id FROM scoring_class_categories a
            JOIN race_classes g ON g.id = a.class_id
            WHERE g.competition_id = $event AND a.rule_id = $rule
            """, ("$event", eventId), ("$rule", ruleId));
        using var rows = command.ExecuteReader();
        var categories = new Dictionary<long, string>();
        while (rows.Read())
            categories.Add(rows.GetInt64(0), rows.GetString(1));
        return categories;
    }

    private static void WriteScoringCategory(SqliteConnection connection, SqliteTransaction transaction, long eventId,
        long classId, (string RuleId, string CategoryId) assignment)
    {
        var rule = ReadAppliedScoringRules(connection, transaction, eventId)?.Team;
        if (rule?.Id != assignment.RuleId || (assignment.CategoryId is not (ScoringCategory.Automatic or ScoringCategory.Excluded)
            && !rule.Team!.Categories.Any(category => category.Id == assignment.CategoryId)))
            throw new RegistrationException("Командне правило змінилося. Відкрийте редагування групи знову.");
        using var command = Command(connection, """
            INSERT INTO scoring_class_categories(class_id, rule_id, category_id) VALUES ($class, $rule, $category)
            ON CONFLICT(class_id, rule_id) DO UPDATE SET category_id = excluded.category_id
            """, ("$class", classId), ("$rule", assignment.RuleId), ("$category", assignment.CategoryId));
        command.Transaction = transaction;
        command.ExecuteNonQuery();
    }
}
