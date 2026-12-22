using PunchDesk.Data;
using PunchDesk.Reports;
using Xunit;

namespace PunchDesk.Tests;

public sealed class TeamResultsTests
{
    [Theory]
    [InlineData(ResultScoring.SideBySide, 1, 100)]
    [InlineData(ResultScoring.SideBySide, 4, 85)]
    [InlineData(ResultScoring.SideBySide, 5, 84)]
    [InlineData(ResultScoring.SideBySide, 89, 1)]
    [InlineData(ResultScoring.SideBySide, null, 0)]
    [InlineData(ResultScoring.Military, 1, 45)]
    [InlineData(ResultScoring.Military, 4, 38)]
    [InlineData(ResultScoring.Military, 5, 36)]
    [InlineData(ResultScoring.Military, 30, 11)]
    [InlineData(ResultScoring.Military, 41, 1)]
    [InlineData(ResultScoring.Military, null, 0)]
    public void PlacePointsMatchTheIofReportsScales(ResultScoring method, int? place, int points) =>
        Assert.Equal(points, IndividualResults.PointsFromPlace(method, place));

    [Fact]
    public void SchoolStandingsCountTheBestResultsAcrossClassesAndBreakTiesByCountedPlaces()
    {
        var snapshot = Snapshot(TeamScoring.SideBySide,
            new ResultGroup("Д5–6", Rows("Ліцей А", 1, 2, 3).Concat(Rows("Б", 1, 4)).Concat(Rows("В", 2, 3)).ToArray()),
            new ResultGroup("Х7-8", Rows(" ліцей А ", 4, 5, 6, 7).Concat(Rows("Г", 2, 3)).Concat(Rows("", 1)).ToArray()),
            new ResultGroup("Ж11–12", Rows("Ліцей А", 1, 2, 3, 4, 5).ToArray()),
            new ResultGroup("Відкрита", Rows("Поза лігою", 1).ToArray()));
        var report = IndividualResultsReport.From(snapshot);
        Assert.False(report.ShowPoints);
        Assert.True(report.ShowTeamResults);
        Assert.Equal(["5–9 класи", "9–12 класи"], report.TeamGroups.Select(group => group.Name));
        Assert.Equal([new TeamResult(1, "Ліцей А", 537), new TeamResult(2, "Б", 185),
            new TeamResult(3, "В", 185), new TeamResult(3, "Г", 185)], report.TeamGroups[0].Teams);
        Assert.Equal(new TeamResult(1, "Ліцей А", 370), Assert.Single(report.TeamGroups[1].Teams));
    }

    [Fact]
    public void MilitaryStandingsUseAllPlacedResultsAndSeparateTheConfiguredCategories()
    {
        var snapshot = Snapshot(TeamScoring.Military,
            new ResultGroup("Ч ВВНЗ", Rows("Академія", 1, 2).Concat(Rows("Альфа", 1)).ToArray()),
            new ResultGroup("Ж ВВНЗ", Rows("академія", 4).Concat(Rows("Бета", 1)).ToArray()),
            new ResultGroup("Ч ЗСУ", Rows("Академія", 5, 41).ToArray()),
            new ResultGroup("Відкрита", Rows("Клуб", 3).ToArray()));
        var report = IndividualResultsReport.From(snapshot with { Competition = snapshot.Competition with { Scoring = ResultScoring.SideBySide } });
        Assert.True(report.ShowPoints);
        Assert.Equal(["ВВНЗ", "ЗСУ", "Загальний залік"], report.TeamGroups.Select(group => group.Name));
        Assert.Equal([new TeamResult(1, "Академія", 125), new TeamResult(2, "Альфа", 45), new TeamResult(3, "Бета", 45)],
            report.TeamGroups[0].Teams);
        Assert.Equal(new TeamResult(1, "Академія", 37), Assert.Single(report.TeamGroups[1].Teams));
        Assert.Equal(new TeamResult(1, "Клуб", 40), Assert.Single(report.TeamGroups[2].Teams));
        Assert.False(IndividualResultsReport.From(snapshot with { Competition = snapshot.Competition with { TeamScoring = TeamScoring.None } })
            .ShowTeamResults);
    }

    private static ResultSnapshot Snapshot(TeamScoring scoring, params ResultGroup[] groups) =>
        new(new Competition(1, "Старт", new DateOnly(2027, 4, 17)) { TeamScoring = scoring }, false, groups);

    private static IEnumerable<IndividualResult> Rows(string team, params int[] places) =>
        places.Select(place => new IndividualResult($"Учасник {place}", team, ReadoutStatus.Ok, TimeSpan.FromMinutes(20), Place: place));
}
