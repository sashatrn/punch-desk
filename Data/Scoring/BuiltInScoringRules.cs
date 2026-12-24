namespace PunchDesk.Data;

internal static class BuiltInScoringRules
{
    private static readonly Dictionary<ResultScoring, string> IndividualIds =
        new() { [ResultScoring.ThousandPoints] = "leader-1000", [ResultScoring.SideBySide] = "side-by-side-individual", [ResultScoring.Military] = "military-individual" };
    private static readonly Dictionary<TeamScoring, string> TeamIds =
        new() { [TeamScoring.SideBySide] = "side-by-side-team", [TeamScoring.Military] = "military-team" };

    private static readonly IReadOnlyDictionary<string, ScoringRule> Rules = IndividualIds.Values.Concat(TeamIds.Values)
        .Concat(["rogaine-individual", "rogaine-team"])
        .ToDictionary(id => id, Load);

    internal static IEnumerable<ScoringRule> All => Rules.Values;
    internal static bool Contains(string id) => Rules.ContainsKey(id);
    internal static ScoringRule? Individual(ResultScoring method) => IndividualIds.TryGetValue(method, out var id) ? Rules[id] : null;
    internal static ScoringRule? Team(TeamScoring method) => TeamIds.TryGetValue(method, out var id) ? Rules[id] : null;
    internal static ResultScoring IndividualMethod(ScoringRule? rule) => IndividualIds.FirstOrDefault(pair => pair.Value == rule?.Id).Key;
    internal static TeamScoring TeamMethod(ScoringRule? rule) => TeamIds.FirstOrDefault(pair => pair.Value == rule?.Id).Key;

    internal static string? LegacyCategory(ScoringRule rule, TeamCategory category)
    {
        if (category == TeamCategory.Excluded)
            return ScoringCategory.Excluded;
        return (TeamMethod(rule), category) switch
        {
            (TeamScoring.SideBySide, TeamCategory.SchoolJunior) => "junior",
            (TeamScoring.SideBySide, TeamCategory.SchoolSenior) => "senior",
            (TeamScoring.Military, TeamCategory.MilitaryAcademies) => "academies",
            (TeamScoring.Military, TeamCategory.MilitaryArmedForces) => "armed-forces",
            (TeamScoring.Military, TeamCategory.MilitaryOverall) => "overall",
            _ => null
        };
    }

    private static ScoringRule Load(string id)
    {
        using var stream = typeof(BuiltInScoringRules).Assembly
            .GetManifestResourceStream($"PunchDesk.Data.Scoring.BuiltIn.{id}.toml")!;
        using var reader = new StreamReader(stream);
        return ScoringToml.Parse(reader.ReadToEnd());
    }
}
