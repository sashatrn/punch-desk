using PunchDesk.Data;

namespace PunchDesk.Reports;

internal sealed record DiplomaEntry(string ParticipantName, string TeamName, string ClassName, int Place);

internal static class DiplomaResults
{
    internal static DiplomaEntry[] ForStage(StageResultsReport report, AwardsGroupOrder order, bool onePerTeam)
    {
        var entries = new List<DiplomaEntry>();
        foreach (var group in AwardsProtocol.ForStageGroups(report, order))
        foreach (var row in group.Rows)
        {
            var place = row.Place!.Value;
            if (row.TeamName is not { } team)
            {
                entries.Add(new DiplomaEntry(row.Name, row.Club, group.Name, place));
                continue;
            }

            var members = row.Members ?? row.Legs?.Select(leg => leg.Name ?? "").ToArray() ?? [];
            var names = members.Where(name => !string.IsNullOrWhiteSpace(name)).ToArray();
            foreach (var name in onePerTeam || names.Length == 0 ? [""] : names)
                entries.Add(new DiplomaEntry(name, team, group.Name, place));
        }

        return entries.ToArray();
    }

    internal static DiplomaEntry[] ForClubs(StageResultsReport report, AwardsGroupOrder order) =>
        (from category in AwardsProtocol.ForClubs(report, order)
         from team in category.Teams
         select new DiplomaEntry("", team.Name, category.Name, team.Place)).ToArray();

    internal static DiplomaEntry[] ForOverall(OverallResultsReport report, AwardsGroupOrder order) =>
        (from category in AwardsProtocol.ForOverall(report, order).Groups
         from row in category.Rows
         select new DiplomaEntry(row.Name, row.Club, category.Name, row.Place!.Value)).ToArray();
}
