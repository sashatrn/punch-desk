using PunchDesk.Data;
using PunchDesk.Reports;
using Xunit;

namespace PunchDesk.Tests;

public sealed class ScoringFormatsTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("punchdesk-scoring-formats-");
    private string DatabasePath => Path.Combine(_folder.FullName, "scoring.db");
    private static readonly DateTimeOffset Start = new(2027, 4, 17, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void RogaineTomlUsesExistingControlAndOvertimeRulesInThePreview()
    {
        var store = new EventStore(DatabasePath);
        var (race, _) = Register(store, CompetitionFormat.Rogaine);
        store.AddReadout(race, Readout(Start, 61));
        var current = store.GetCompetitions().Single().Rogaine!;
        var proposed = current with { PenaltyPerMinute = 3, MaxOvertimeMinutes = 0 };
        var draft = ScoringToml.Parse(ScoringToml.CreateRogaine("Без перевищення", ScoringRuleType.Individual, proposed));
        Assert.Equal(proposed, draft.Rogaine);

        var diff = store.CompareRogaineScoring(race, draft)!.Value;
        var before = Assert.Single(Assert.Single(diff.Before.Groups).Rows);
        var after = Assert.Single(Assert.Single(diff.After.Groups).Rows);
        Assert.NotNull(before.Place);
        Assert.Equal("Перевищення часу", after.Status);
        Assert.Null(after.Place);
        Assert.Equal(current, store.GetCompetitions().Single().Rogaine);
        Assert.Throws<RegistrationException>(() => store.CompareRogaineScoring(race,
            BuiltInScoringRules.All.Single(rule => rule.Id == "rogaine-team")));
    }

    [Fact]
    public void ExplicitRogaineIntervalAndUnlimitedOvertimeRoundTrip()
    {
        var team = new RogaineRules(120, 5, MaxOvertimeMinutes: null, MaxTeamControlIntervalMinutes: 2);
        var text = ScoringToml.CreateRogaine("Командний тест", ScoringRuleType.Team, team);
        Assert.Equal(team, ScoringToml.Parse(text).Rogaine);
        Assert.Throws<RegistrationException>(() => ScoringToml.Parse(text.Replace("type = \"team\"", "type = \"individual\"")));
    }

    [Fact]
    public void TeamRogainePreviewUsesAllMemberPunchesAndTheProposedInterval()
    {
        var store = new EventStore(DatabasePath);
        var (race, group) = Register(store, CompetitionFormat.TeamRogaine);
        store.AddParticipants(race, [new ParticipantRow { FamilyName = "Коваль", GivenName = "Ірина", ClassName = "Ж21", Chip = "802" }]);
        store.SaveRogaineTeam(race, null, 1, "Компас", group, store.GetParticipants(race).Select(row => row.Id).ToArray());
        var date = DateOnly.FromDateTime(Start.DateTime);
        var startTime = new TimeOnly(10, 0);
        store.SetTeamRogaineStart(race, startTime);
        var sharedStart = TeamRogaineResults.ResolveStart(date, startTime)!.Value;
        store.AddReadout(race, Readout(sharedStart, 20));
        store.AddReadout(race, new CardReadoutInput(802, sharedStart.AddMinutes(22), sharedStart, sharedStart.AddMinutes(21),
            [new(31, sharedStart.AddMinutes(12))]));
        var settings = store.GetCompetitions().Single().Rogaine! with { MaxTeamControlIntervalMinutes = 1 };
        var rule = ScoringToml.Parse(ScoringToml.CreateRogaine("Контроль інтервалу", ScoringRuleType.Team, settings));
        var preview = store.CompareRogaineScoring(race, rule)!.Value;
        Assert.True(preview.Before.Groups.Single().Rows.Single().Net > 0);
        var row = preview.After.Groups.Single().Rows.Single();
        Assert.Equal(0, row.Net);
        Assert.Equal("21:00", row.Time);
        Assert.Equal("OK", row.Status);
        Assert.Null(store.GetCompetitions().Single().Rogaine!.MaxTeamControlIntervalMinutes);
    }

    [Fact]
    public void OverallUsesItsOwnVersionedIndividualRuleAtEachSelectedStage()
    {
        var store = new EventStore(DatabasePath);
        var (race, group) = Register(store, CompetitionFormat.Classic);
        store.AddReadout(race, Readout(Start, 20));
        var second = store.AddStage(race, "Другий день", DateOnly.FromDateTime(Start.DateTime).AddDays(1));
        var scope = store.ForStage(second);
        scope.UpdateClass(race, group, "Ж21", scope.AddCourse(race, "День 2", "31"));
        scope.AddReadout(race, Readout(Start.AddDays(1), 21));

        var chosen = store.SaveScoringRule("""
            schema_version = 1
            id = "two-day-10"
            type = "individual"
            name = "10 балів за етап"
            [points]
            by_place = [10]
            """);
        var overall = store.GetOverallResultsSettings(race);
        store.ApplyScoringRules(race, new AppliedScoringRules(BuiltInScoringRules.Individual(ResultScoring.ThousandPoints), null));
        store.SetOverallResultsSettings(race, overall with { Rule = chosen.Rule });
        store.SaveScoringRule(chosen.Rule.Source.Replace("by_place = [10]", "by_place = [20]"), chosen);
        var reopened = new EventStore(DatabasePath);
        Assert.Equal(1000, reopened.GetResults(race)!.Groups.Single().Rows.Single().Points);
        var report = OverallResultsReport.From(reopened.GetOverallResults(race)!);
        Assert.Equal("Сума балів · 10 балів за етап", report.Method);
        Assert.Equal("20", report.Groups.Single().Rows.Single().Total);
    }

    private static (long Race, long Group) Register(EventStore store, CompetitionFormat format)
    {
        var race = store.AddCompetition("Тест", DateOnly.FromDateTime(Start.DateTime), format);
        var group = store.AddClass(race, "Ж21", store.AddCourse(race, "Коротка", "31"));
        store.AddParticipants(race, [new ParticipantRow { FamilyName = "Лис", GivenName = "Олена", ClassName = "Ж21", Chip = "801" }]);
        return (race, group);
    }

    private static CardReadoutInput Readout(DateTimeOffset start, int minutes) =>
        new(801, start.AddMinutes(minutes + 1), start, start.AddMinutes(minutes), [new(31, start.AddMinutes(10))]);

    public void Dispose() => _folder.Delete(recursive: true);
}
