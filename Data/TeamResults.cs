using System.Globalization;
using System.Text.RegularExpressions;

namespace PunchDesk.Data;

internal sealed record TeamResult(int Place, string Name, int Points);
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
        IEnumerable<TeamResultGroup> groups = snapshot.Competition.TeamScoring switch
        {
            TeamScoring.SideBySide =>
            [
                Rank("5–9 класи", snapshot.Groups.Where(group => JuniorClasses.IsMatch(group.Name.Trim())), ResultScoring.SideBySide, limit: 6),
                Rank("9–12 класи", snapshot.Groups.Where(group => SeniorClasses.IsMatch(group.Name.Trim())), ResultScoring.SideBySide, limit: 4)
            ],
            TeamScoring.Military => snapshot.Groups.GroupBy(group => MilitaryGroup(group.Name)).OrderBy(group => group.Key.Order)
                .Select(group => Rank(group.Key.Name, group, ResultScoring.Military)),
            _ => []
        };
        return groups.Where(group => group.Teams.Count > 0).ToArray();
    }

    private static (int Order, string Name) MilitaryGroup(string name)
    {
        if (name.Contains("ВВНЗ", StringComparison.OrdinalIgnoreCase))
            return (0, "ВВНЗ");
        if (name.Contains("ЗСУ", StringComparison.OrdinalIgnoreCase))
            return (1, "ЗСУ");
        return (2, "Загальний залік");
    }

    private sealed record TeamScore(string Name, int Points, int[] CountedPlaces);

    private static TeamResultGroup Rank(string name, IEnumerable<ResultGroup> groups, ResultScoring scale, int? limit = null)
    {
        var teams = groups.SelectMany(group => group.Rows)
            .Where(row => !string.IsNullOrWhiteSpace(row.Club))
            .GroupBy(row => row.Club.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(team =>
            {
                var validPlaces = team.Select(row => row.Place).OfType<int>().Order();
                var countedPlaces = (limit is int count ? validPlaces.Take(count) : validPlaces).ToArray();
                return new TeamScore(team.Key, countedPlaces.Sum(place => IndividualResults.PointsFromPlace(scale, place)), countedPlaces);
            })
            .Where(team => !limit.HasValue || team.Points > 0).ToArray();
        Array.Sort(teams, (left, right) =>
        {
            var comparison = Compare(left, right, comparePlaces: limit.HasValue);
            return comparison != 0 ? comparison : TeamNameOrder.Compare(left.Name, right.Name);
        });

        var place = 0;
        var ranked = teams.Select((team, index) =>
        {
            if (!limit.HasValue || index == 0 || Compare(teams[index - 1], team, comparePlaces: true) != 0)
                place = index + 1;
            return new TeamResult(place, team.Name, team.Points);
        }).ToArray();
        return new TeamResultGroup(name, ranked);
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
