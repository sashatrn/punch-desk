using System.Globalization;
using System.Text.RegularExpressions;

namespace PunchDesk.Data;

public enum TeamCategory
{
    Automatic = 0, Excluded = 1, SchoolJunior = 2, SchoolSenior = 3,
    MilitaryAcademies = 4, MilitaryArmedForces = 5, MilitaryOverall = 6
}

internal sealed record TeamResult(int Place, string Name, long Points)
{
    internal long[]? CountedParticipantIds { get; init; }
}
internal sealed record TeamResultGroup(string Name, IReadOnlyList<TeamResult> Teams);

internal static class TeamResults
{
    private const string SchoolClassPrefix = @"^(?:(?:Ч|Ж|Х|Д|M|W|Mix|Мікс(?:и)?)\s*)?";
    private const string SchoolClassSuffix = @"(?:\s*клас(?:и|ів)?)?$";
    private static readonly Regex JuniorClasses = new(SchoolClassPrefix + @"(?:5\s*[-–]\s*6|7\s*[-–]\s*8|9|5\s*[-–]\s*9)" + SchoolClassSuffix,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SeniorClasses = new(SchoolClassPrefix + @"(?:9\s*[-–]\s*10|11\s*[-–]\s*12|9\s*[-–]\s*12)" + SchoolClassSuffix,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly StringComparer TeamNameOrder = StringComparer.Create(CultureInfo.GetCultureInfo("uk-UA"), ignoreCase: true);

    internal static IReadOnlyList<TeamResultGroup> Build(ResultSnapshot snapshot)
    {
        if (snapshot.Competition.Rules is { } rules)
            return rules.Team is { } team && snapshot.ScoringError is null ? BuildFromIndividualPoints(snapshot.Groups, team) : [];

        var method = snapshot.Competition.TeamScoring;
        var groups = snapshot.Groups.ToLookup(group => ResolveCategory(method, group.Name, group.TeamCategory));
        var scoring = method == TeamScoring.SideBySide ? ResultScoring.SideBySide : ResultScoring.Military;
        var ranked = LegacyCategories(method).Select(category => Rank(CategoryLabel(category), groups[category], scoring,
            category switch { TeamCategory.SchoolJunior => 6, TeamCategory.SchoolSenior => 4, _ => null }));
        return ranked.Where(group => group.Teams.Count > 0).ToArray();
    }

    internal static IReadOnlyList<string> CategoryNames(Competition competition) => competition.Rules is { } rules
        ? rules.Team?.Team?.Categories.Select(category => category.Name).ToArray() ?? []
        : LegacyCategories(competition.TeamScoring).Select(CategoryLabel).ToArray();

    private static TeamCategory[] LegacyCategories(TeamScoring method) => method switch
    {
        TeamScoring.SideBySide => [TeamCategory.SchoolJunior, TeamCategory.SchoolSenior],
        TeamScoring.Military => [TeamCategory.MilitaryAcademies, TeamCategory.MilitaryArmedForces, TeamCategory.MilitaryOverall],
        _ => []
    };

    private static IReadOnlyList<TeamResultGroup> BuildFromIndividualPoints(IReadOnlyList<ResultGroup> groups, ScoringRule rule)
    {
        var method = rule.Team!;
        var byCategory = groups.ToLookup(group => method.Resolve(group.Name,
            group.ScoringCategoryId ?? BuiltInScoringRules.LegacyCategory(rule, group.TeamCategory))?.Id);
        var results = new List<TeamResultGroup>(method.Categories.Count);
        foreach (var category in method.Categories)
        {
            var take = category.Take ?? method.Take;
            var clubs = byCategory[category.Id].SelectMany(group => group.Rows)
                .Where(row => !string.IsNullOrWhiteSpace(row.Club))
                .GroupBy(row => row.Club.Trim(), StringComparer.OrdinalIgnoreCase);
            var teams = clubs.Select(club =>
            {
                var counted = club.Where(row => row.Place.HasValue && row.Points.HasValue)
                    .OrderByDescending(row => row.Points).ThenBy(row => row.Place).Take(take ?? int.MaxValue).ToArray();
                return new TeamScore(club.Key, counted.Sum(row => (long)row.Points!.Value),
                    counted.Select(row => row.Place!.Value).Order().ToArray(), counted.Select(row => row.ParticipantId).ToArray());
            }).Where(team => method.IncludeZeroPoints || team.Points > 0).ToArray();
            if (teams.Length > 0)
                results.Add(new TeamResultGroup(category.Name, RankTeams(teams, method.BreakTiesByPlace)));
        }
        return results;
    }

    internal static TeamCategory ResolveCategory(TeamScoring method, string name, TeamCategory category = TeamCategory.Automatic)
    {
        if (category == TeamCategory.Excluded || method == TeamScoring.None)
            return TeamCategory.Excluded;
        if (CategoryMethod(category) == method)
            return category;

        return method switch
        {
            TeamScoring.SideBySide when JuniorClasses.IsMatch(name.Trim()) => TeamCategory.SchoolJunior,
            TeamScoring.SideBySide when SeniorClasses.IsMatch(name.Trim()) => TeamCategory.SchoolSenior,
            TeamScoring.Military when name.Contains("ВВНЗ", StringComparison.OrdinalIgnoreCase) => TeamCategory.MilitaryAcademies,
            TeamScoring.Military when name.Contains("ЗСУ", StringComparison.OrdinalIgnoreCase) => TeamCategory.MilitaryArmedForces,
            TeamScoring.Military => TeamCategory.MilitaryOverall,
            _ => TeamCategory.Excluded
        };
    }

    internal static TeamScoring CategoryMethod(TeamCategory category) => category switch
    {
        TeamCategory.SchoolJunior or TeamCategory.SchoolSenior => TeamScoring.SideBySide,
        TeamCategory.MilitaryAcademies or TeamCategory.MilitaryArmedForces or TeamCategory.MilitaryOverall => TeamScoring.Military,
        _ => TeamScoring.None
    };

    internal static string MethodLabel(TeamScoring method) => method switch
    {
        TeamScoring.SideBySide => "Пліч-о-пліч",
        TeamScoring.Military => "Військовий",
        _ => "Вимкнено"
    };

    internal static string CategoryLabel(TeamCategory category) => category switch
    {
        TeamCategory.Automatic => "Автоматично",
        TeamCategory.Excluded => "Поза командним заліком",
        TeamCategory.SchoolJunior => "5–9 класи",
        TeamCategory.SchoolSenior => "9–12 класи",
        TeamCategory.MilitaryAcademies => "ВВНЗ",
        TeamCategory.MilitaryArmedForces => "ЗСУ",
        TeamCategory.MilitaryOverall => "Загальний залік",
        _ => throw new ArgumentOutOfRangeException(nameof(category))
    };

    private sealed record TeamScore(string Name, long Points, int[] CountedPlaces, long[]? CountedParticipantIds = null);

    private static TeamResultGroup Rank(string name, IEnumerable<ResultGroup> groups, ResultScoring scale, int? limit = null)
    {
        var teams = groups.SelectMany(group => group.Rows)
            .Where(row => !string.IsNullOrWhiteSpace(row.Club))
            .GroupBy(row => row.Club.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(team =>
            {
                var validPlaces = team.Select(row => row.Place).OfType<int>().Order();
                var countedPlaces = (limit is int count ? validPlaces.Take(count) : validPlaces).ToArray();
                return new TeamScore(team.Key, countedPlaces.Sum(place => (long)IndividualResults.PointsFromPlace(scale, place)), countedPlaces);
            })
            .Where(team => !limit.HasValue || team.Points > 0).ToArray();
        return new TeamResultGroup(name, RankTeams(teams, comparePlaces: limit.HasValue));
    }

    private static TeamResult[] RankTeams(TeamScore[] teams, bool comparePlaces)
    {
        Array.Sort(teams, (left, right) =>
        {
            var comparison = Compare(left, right, comparePlaces);
            return comparison != 0 ? comparison : TeamNameOrder.Compare(left.Name, right.Name);
        });

        var place = 0;
        return teams.Select((team, index) =>
        {
            if (!comparePlaces || index == 0 || Compare(teams[index - 1], team, comparePlaces) != 0)
                place = index + 1;
            return new TeamResult(place, team.Name, team.Points) { CountedParticipantIds = team.CountedParticipantIds };
        }).ToArray();
    }

    private static int Compare(TeamScore left, TeamScore right, bool comparePlaces)
    {
        var points = right.Points.CompareTo(left.Points);
        if (points != 0 || !comparePlaces)
            return points;

        // Comparing sorted places is equivalent to comparing counts of firsts, seconds, and so on.
        for (var index = 0; index < Math.Min(left.CountedPlaces.Length, right.CountedPlaces.Length); index++)
        {
            var place = left.CountedPlaces[index].CompareTo(right.CountedPlaces[index]);
            if (place != 0)
                return place;
        }
        return right.CountedPlaces.Length.CompareTo(left.CountedPlaces.Length);
    }
}
