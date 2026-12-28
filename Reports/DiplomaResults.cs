using PunchDesk.Data;

namespace PunchDesk.Reports;

internal sealed record DiplomaEntry(string ParticipantName, string TeamName, string ClassName, int Place);

internal static class DiplomaResults
{
    internal static DiplomaEntry[] ForStage(StageResultsReport report, bool onePerTeam)
    {
        var entries = new List<DiplomaEntry>();
        foreach (var group in report.Groups)
        foreach (var row in group.Rows)
        {
            if (row.Place is not int place || !AwardsProtocol.IsAwardPlace(place))
                continue;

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

    internal static DiplomaEntry[] ForClubs(StageResultsReport report) =>
        (from category in report.TeamGroups
         from team in category.Teams
         where AwardsProtocol.IsAwardPlace(team.Place)
         select new DiplomaEntry("", team.Name, category.Name, team.Place)).ToArray();

    internal static DiplomaEntry[] ForOverall(OverallResultsSnapshot snapshot) =>
        (from category in snapshot.Groups
         from row in category.Rows
         where AwardsProtocol.IsAwardPlace(row.Place)
         select new DiplomaEntry(row.Name, row.Club, category.Name, row.Place!.Value)).ToArray();
}
