using System.Text.RegularExpressions;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Serialization;

namespace PunchDesk.Data;

internal static class ScoringToml
{
    internal const int MaximumLength = 32768;
    private static readonly Regex Identifier = new(@"\A[a-z0-9][a-z0-9_-]{0,79}\z", RegexOptions.CultureInvariant);

    internal static ScoringRule Parse(string source)
    {
        var table = Read(source);
        if (Number(table, "schema_version") != 1)
            throw new RegistrationException("Підтримується лише schema_version = 1.");
        var id = Key(table, "id");
        var name = Text(table, "name");
        var description = Text(table, "description", optional: true) ?? "";
        if (Text(table, "format", optional: true) is { } format)
        {
            if (format != "rogaine")
                throw new RegistrationException("Поле format приймає rogaine або лишається відсутнім для класичної дистанції.");
            var type = Text(table, "type") switch
            {
                "individual" => ScoringRuleType.Individual,
                "team" => ScoringRuleType.Team,
                _ => throw new RegistrationException("Поле type приймає individual або team.")
            };
            return new ScoringRule(id, name, description, type, source, Rogaine: ReadRogaine(table, type));
        }
        return Text(table, "type") switch
        {
            "individual" => new ScoringRule(id, name, description, ScoringRuleType.Individual, source, Individual: ReadIndividual(table)),
            "team" => new ScoringRule(id, name, description, ScoringRuleType.Team, source, Team: ReadTeam(table)),
            _ => throw new RegistrationException("Поле type приймає individual або team.")
        };
    }

    internal static string CreateRogaine(string name, ScoringRuleType type, RogaineRules rules)
    {
        var settings = new TomlTable
        {
            ["limit_minutes"] = (long)rules.LimitMinutes, ["penalty_per_minute"] = (long)rules.PenaltyPerMinute
        };
        if (rules.MaxOvertimeMinutes is int overtime)
            settings["max_overtime_minutes"] = (long)overtime;
        if (type == ScoringRuleType.Team && rules.MaxTeamControlIntervalMinutes is int interval)
            settings["max_control_interval_minutes"] = (long)interval;
        return TomlSerializer.Serialize(new TomlTable
        {
            ["schema_version"] = 1L, ["id"] = $"rule-{Guid.NewGuid():N}", ["name"] = name,
            ["type"] = type == ScoringRuleType.Team ? "team" : "individual", ["format"] = "rogaine", ["rogaine"] = settings
        });
    }

    private static RogaineRules ReadRogaine(TomlTable table, ScoringRuleType type)
    {
        Fields(table, "format", "rogaine");
        if (!table.TryGetValue("rogaine", out var value) || value is not TomlTable settings)
            throw new RegistrationException("Додайте секцію [rogaine].");
        Known(settings, type == ScoringRuleType.Team
            ? ["limit_minutes", "penalty_per_minute", "max_overtime_minutes", "max_control_interval_minutes"]
            : ["limit_minutes", "penalty_per_minute", "max_overtime_minutes"]);
        var limit = Number(settings, "limit_minutes", minimum: 1);
        var penalty = Number(settings, "penalty_per_minute");
        var overtime = Number(settings, "max_overtime_minutes");
        if (limit is null or > RogaineRules.MaxLimitMinutes || penalty is null or > RogaineRules.MaxPoints || overtime > RogaineRules.MaxLimitMinutes)
            throw new RegistrationException("Перевірте ліміт, штраф та допустиме перевищення в секції [rogaine].");
        return new RogaineRules(limit.Value, penalty.Value, overtime, Number(settings, "max_control_interval_minutes"));
    }

    internal static string Copy(ScoringRule original, string name)
    {
        var options = new TomlSerializerOptions { MetadataStore = new TomlMetadataStore() };
        var table = Read(original.Source, options);
        table["id"] = $"rule-{Guid.NewGuid():N}";
        table["name"] = name;
        return TomlSerializer.Serialize(table, options);
    }

    internal static (string Name, string? Formula, string? Places, string? Otherwise, string? Take) Form(string source)
    {
        var table = Read(source);
        if (table.TryGetValue("points", out var value) && value is TomlTable points)
        {
            var places = points.TryGetValue("by_place", out var scale) && scale is TomlArray items
                ? string.Join(", ", items) : null;
            return (Text(table, "name"), Text(points, "formula", true), places,
                Text(points, "otherwise", true), null);
        }
        return (Text(table, "name"), null, null, null, Number(table, "take")?.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    internal static string EditForm(string source, string name, string? formula, string? places, string? otherwise, string? take,
        IReadOnlyDictionary<string, string?> categoryQuotas)
    {
        var options = new TomlSerializerOptions { MetadataStore = new TomlMetadataStore() };
        var table = Read(source, options);
        table["name"] = name.Trim();
        if (table.TryGetValue("points", out var value) && value is TomlTable points)
        {
            if (places is not null)
            {
                var list = new TomlArray();
                foreach (var part in places.Split(','))
                {
                    if (!int.TryParse(part.Trim(), out var number) || number < 0)
                        throw new RegistrationException("Укажіть цілі невід’ємні бали через кому.");
                    list.Add((long)number);
                }
                points["by_place"] = list;
                if (string.IsNullOrWhiteSpace(otherwise)) points.Remove("otherwise");
                else points["otherwise"] = otherwise.Trim();
            }
            else if (formula is not null)
                points["formula"] = formula.Trim();
        }
        else
        {
            SetQuota(table, take);
            if (table.TryGetValue("categories", out var definitions) && definitions is TomlTableArray categories)
                foreach (var category in categories)
                    if (categoryQuotas.TryGetValue(Key(category, "id"), out var quota))
                        SetQuota(category, quota);
        }
        return TomlSerializer.Serialize(table, options);

        static void SetQuota(TomlTable target, string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
                target.Remove("take");
            else if (int.TryParse(text.Trim(), out var quota) && quota > 0)
                target["take"] = (long)quota;
            else
                throw new RegistrationException("Ліміт результатів має бути цілим додатним числом.");
        }
    }

    private static TomlTable Read(string source, TomlSerializerOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(source) || source.Length > MaximumLength)
            throw new RegistrationException("Вставте правило TOML розміром до 32 768 символів.");
        try
        {
            return TomlSerializer.Deserialize<TomlTable>(source, options)
                ?? throw new RegistrationException("Правило TOML порожнє.");
        }
        catch (TomlException error)
        {
            throw new RegistrationException($"Помилка TOML · {error.Message}");
        }
    }

    private static IndividualScoringRule ReadIndividual(TomlTable table)
    {
        Fields(table, "points");
        if (!table.TryGetValue("points", out var value) || value is not TomlTable points)
            throw new RegistrationException("Додайте секцію [points].");
        Known(points, "formula", "by_place", "otherwise", "unplaced");
        var formula = Text(points, "formula", optional: true);
        var otherwise = Text(points, "otherwise", optional: true);
        var places = Array(points, "by_place", item => item is long number && number is >= 0 and <= int.MaxValue
            ? (int)number : throw new RegistrationException("by_place приймає лише невід’ємні цілі числа."));
        if (formula is null ? places.Length == 0 : places.Length != 0 || otherwise is not null)
            throw new RegistrationException("Задайте або formula, або таблицю by_place з необов’язковим otherwise.");
        return new(places, ScoringFormula.Parse(formula), ScoringFormula.Parse(otherwise), Number(points, "unplaced"));
    }

    private static ClubScoringRule ReadTeam(TomlTable table)
    {
        Fields(table, "take", "tie_break", "include_zero_points", "fallback_category", "categories");
        var take = Number(table, "take", minimum: 1);
        var byPlace = (Text(table, "tie_break", optional: true) ?? "best_places") switch
        {
            "best_places" => true,
            "club_name" => false,
            _ => throw new RegistrationException("tie_break приймає best_places або club_name.")
        };
        var includeZero = table.TryGetValue("include_zero_points", out var flag)
            ? flag is bool value ? value : throw new RegistrationException("include_zero_points приймає true або false.")
            : false;
        var fallback = Text(table, "fallback_category", optional: true);
        if (!table.TryGetValue("categories", out var raw))
        {
            if (fallback is not null)
                throw new RegistrationException("Задайте категорію для fallback_category.");
            return new(take, byPlace, includeZero, [ScoringCategory.Overall], ScoringCategory.Overall.Id);
        }

        if (raw is not TomlTableArray entries || entries.Count is < 1 or > 100)
            throw new RegistrationException("Вкажіть від 1 до 100 секцій [[categories]].");
        var categories = entries.Select(ReadCategory).ToArray();
        if (categories.Select(category => category.Id).Distinct().Count() != categories.Length)
            throw new RegistrationException("Ідентифікатори категорій мають бути унікальними.");
        if (fallback is not null && categories.All(category => category.Id != fallback))
            throw new RegistrationException("fallback_category має посилатися на наявну категорію.");
        return new(take, byPlace, includeZero, categories, fallback);
    }

    private static ScoringCategory ReadCategory(TomlTable table)
    {
        Known(table, "id", "name", "take", "match_names", "match_contains", "match_regex");
        var id = Key(table, "id");
        if (id is ScoringCategory.Automatic or ScoringCategory.Excluded)
            throw new RegistrationException("automatic і excluded зарезервовані для прив’язок груп.");
        var name = Text(table, "name");
        var names = Array(table, "match_names", item => item is string value && !string.IsNullOrWhiteSpace(value)
            ? value.Trim() : throw new RegistrationException("match_names приймає лише назви груп."));
        var pattern = Text(table, "match_regex", optional: true, maximum: 500);
        Regex? regex = null;
        if (pattern is not null)
        {
            try
            {
                regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException)
            {
                throw new RegistrationException($"Некоректний match_regex для «{name}» · {error.Message}");
            }
        }
        return new(id, name, Number(table, "take", minimum: 1), names,
            Text(table, "match_contains", optional: true), regex);
    }

    private static string Key(TomlTable table, string field)
    {
        var value = Text(table, field);
        if (!Identifier.IsMatch(value))
            throw new RegistrationException($"Поле {field} приймає до 80 малих латинських літер, цифр, дефісів і підкреслень.");
        return value;
    }

    private static string Text(TomlTable table, string field) => Text(table, field, optional: false)!;

    private static string? Text(TomlTable table, string field, bool optional, int maximum = 1000)
    {
        if (!table.TryGetValue(field, out var value) && optional)
            return null;
        if (value is not string text || string.IsNullOrWhiteSpace(text) || text.Length > maximum)
            throw new RegistrationException($"Поле {field} має містити текст до {maximum} символів.");
        return text.Trim();
    }

    private static int? Number(TomlTable table, string field, int minimum = 0)
    {
        if (!table.TryGetValue(field, out var value))
            return null;
        if (value is not long number || number < minimum || number > int.MaxValue)
            throw new RegistrationException($"Поле {field} має бути цілим числом від {minimum}.");
        return (int)number;
    }

    private static T[] Array<T>(TomlTable table, string field, Func<object?, T> convert)
    {
        if (!table.TryGetValue(field, out var value))
            return [];
        if (value is not TomlArray items || items.Count is < 1 or > 1000)
            throw new RegistrationException($"Поле {field} має бути непорожнім списком до 1000 елементів.");
        return items.Select(convert).ToArray();
    }

    private static void Fields(TomlTable table, params string[] specific) =>
        Known(table, ["schema_version", "id", "name", "type", "description", ..specific]);

    private static void Known(TomlTable table, params string[] keys)
    {
        if (table.Keys.FirstOrDefault(key => !keys.Contains(key, StringComparer.Ordinal)) is { } unknown)
            throw new RegistrationException($"Невідоме поле «{unknown}».");
    }
}
