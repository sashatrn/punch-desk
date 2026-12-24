using System.Text.RegularExpressions;

namespace PunchDesk.Data;

internal enum ScoringRuleType { Individual, Team }

internal sealed record ScoringRule(string Id, string Name, string Description, ScoringRuleType Type,
    string Source, IndividualScoringRule? Individual = null, ClubScoringRule? Team = null, RogaineRules? Rogaine = null)
{
    public override string ToString() => Name;
}

internal sealed record IndividualScoringRule(int[] ByPlace, ScoringFormula? Formula, ScoringFormula? Otherwise, int? Unplaced)
{
    internal int? Score(int place, TimeSpan leader, TimeSpan time)
    {
        if (place <= ByPlace.Length)
            return ByPlace[place - 1];

        return (Formula ?? Otherwise)?.Evaluate(place, leader, time);
    }
}

internal sealed record ClubScoringRule(int? Take, bool BreakTiesByPlace, bool IncludeZeroPoints,
    IReadOnlyList<ScoringCategory> Categories, string? FallbackCategory)
{
    internal ScoringCategory? Resolve(string name, string? assigned)
    {
        if (assigned is not null && assigned != ScoringCategory.Automatic)
            return Categories.FirstOrDefault(category => category.Id == assigned);

        name = name.Trim();
        var matches = Categories.Where(category => category.Matches(name)).Take(2).ToArray();
        return matches.Length switch
        {
            1 => matches[0],
            0 => Categories.FirstOrDefault(category => category.Id == FallbackCategory),
            _ => null
        };
    }
}

internal sealed record ScoringCategory(string Id, string Name, int? Take = null, string[]? Names = null,
    string? Contains = null, Regex? Pattern = null)
{
    internal const string Automatic = "automatic";
    internal const string Excluded = "excluded";
    internal static readonly ScoringCategory Overall = new("overall", "Загальний залік");

    internal bool Matches(string name) => Names?.Contains(name, StringComparer.OrdinalIgnoreCase) == true
        || Contains is { } text && name.Contains(text, StringComparison.OrdinalIgnoreCase)
        || Pattern?.IsMatch(name) == true;
}

internal sealed record AppliedScoringRules(ScoringRule? Individual, ScoringRule? Team);
