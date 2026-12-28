using PunchDesk.Data;

namespace PunchDesk.Reports;

internal static class AwardsProtocol
{
    private static bool IsAwardPlace(int? place) => place is >= 1 and <= 3;

    internal static AwardsGroupOrder ApplyOrder(AwardsGroupOrder available, AwardsGroupOrder saved) => new(
        OrderGroups(available.Groups, name => name, saved.Groups),
        OrderGroups(available.ClubCategories, name => name, saved.ClubCategories));

    internal static StageResultsReport ForStage(StageResultsReport report, AwardsGroupOrder order)
    {
        var clubs = ForClubs(report, order);
        return report with
        {
            Groups = ForStageGroups(report, order),
            ShowTeamResults = clubs.Length > 0,
            TeamGroups = clubs
        };
    }

    internal static StageResultsReport.Group[] ForStageGroups(StageResultsReport report, AwardsGroupOrder order) =>
        OrderGroups(report.Groups
            .Select(group => group with { Rows = group.Rows.Where(row => IsAwardPlace(row.Place)).ToArray() })
            .Where(group => group.Rows.Count > 0), group => group.Name, order.Groups);

    internal static TeamResultGroup[] ForClubs(StageResultsReport report, AwardsGroupOrder order) => report.ShowTeamResults
        ? OrderGroups(report.TeamGroups
            .Select(group => group with { Teams = group.Teams.Where(team => IsAwardPlace(team.Place)).ToArray() })
            .Where(group => group.Teams.Count > 0), group => group.Name, order.ClubCategories)
        : [];

    internal static OverallResultsReport ForOverall(OverallResultsReport report, AwardsGroupOrder order) => report with
    {
        Groups = OrderGroups(report.Groups
            .Select(group => group with { Rows = group.Rows.Where(row => IsAwardPlace(row.Place)).ToArray() })
            .Where(group => group.Rows.Count > 0), group => group.Name, order.Groups)
    };

    internal static T[] OrderGroups<T>(IEnumerable<T> groups, Func<T, string> getName, IReadOnlyList<string> priority)
    {
        var positions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < priority.Count; index++)
            positions.TryAdd(priority[index].Trim(), index);

        // OrderBy is stable. Groups outside the saved order keep their usual relative order.
        return groups.OrderBy(group => positions.GetValueOrDefault(getName(group).Trim(), int.MaxValue)).ToArray();
    }
}
