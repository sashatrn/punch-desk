using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PunchDesk.Data;
using PunchDesk.Reports;
using PunchDesk.Views;
using Xunit;

namespace PunchDesk.Tests;

public sealed class ScoringApplicationTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("punchdesk-scoring-");
    private string DatabasePath => Path.Combine(_directory.FullName, "test.db");
    private static readonly DateTimeOffset Start = new(2027, 4, 17, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void LegacyTeamUsesItsSavedScaleUntilApplyThenCountsTheSelectedIndividualPoints()
    {
        var store = new EventStore(DatabasePath);
        var (race, _) = CreateCompetition(store);
        store.SetResultScoring(race, ResultScoring.ThousandPoints, TeamScoring.SideBySide);
        var before = store.GetResults(race)!;
        Assert.Equal(100, Assert.Single(TeamResults.Build(before).Single().Teams).Points);

        var team = BuiltInScoringRules.Team(TeamScoring.SideBySide)!;
        var selected = new AppliedScoringRules(BuiltInScoringRules.Individual(ResultScoring.ThousandPoints), team);
        var preview = store.CompareScoring(race, selected)!.Value;
        Assert.Equal(100, TeamResults.Build(preview.Before).Single().Teams.Single().Points);
        Assert.Equal(1000, TeamResults.Build(preview.After).Single().Teams.Single().Points);
        Assert.Null(store.GetAppliedScoringRules(race));

        int updates = 0;
        store.ResultsChanged += id => updates += id == race ? 1 : 0;
        store.ApplyScoringRules(race, selected);
        Assert.Equal(1, updates);
        var reopened = new EventStore(DatabasePath);
        Assert.Equal(1000, StageResultsReport.Load(reopened, race)!.TeamGroups.Single().Teams.Single().Points);
        Assert.Throws<RegistrationException>(() => store.ApplyScoringRules(race, new AppliedScoringRules(null, team)));
        reopened.SetResultScoring(race, ResultScoring.Military);
        Assert.Equal(45, StageResultsReport.Load(reopened, race)!.TeamGroups.Single().Teams.Single().Points);
    }

    [Fact]
    public void CustomRevisionsKeepCompetitionSnapshotsAndManualCategories()
    {
        var store = new EventStore(DatabasePath);
        var (race, group) = CreateCompetition(store);
        var source = ScoringToml.Copy(BuiltInScoringRules.Team(TeamScoring.SideBySide)!, "Моя ліга");
        var original = store.SaveScoringRule(source);
        var individual = BuiltInScoringRules.Individual(ResultScoring.ThousandPoints);
        store.ApplyScoringRules(race, new AppliedScoringRules(individual, original.Rule));
        store.UpdateClass(race, group.Id, group.Name, group.CourseId, null, (original.Rule.Id, "senior"));

        var next = store.SaveScoringRule(source.Replace("9–12 класи", "Старша категорія"), original);
        Assert.Equal(2, next.Revision);
        Assert.Equal("9–12 класи", TeamResults.Build(store.GetResults(race)!).Single().Name);
        Assert.Throws<RegistrationException>(() => store.SaveScoringRule(source, original));

        store.ApplyScoringRules(race, new AppliedScoringRules(individual, next.Rule));
        Assert.Equal("Старша категорія", TeamResults.Build(store.GetResults(race)!).Single().Name);
    }

    [Fact]
    public void ClubQuotaUsesScoresBeforePlacesAndSumsOnlyTheCountedAthletes()
    {
        var rule = ScoringToml.Parse("""
            schema_version = 1
            id = "four"
            name = "Четвірка"
            type = "team"
            take = 4
            """);
        var competition = new Competition(1, "Тест", DateOnly.FromDateTime(Start.DateTime))
        {
            Rules = new AppliedScoringRules(BuiltInScoringRules.Individual(ResultScoring.ThousandPoints), rule)
        };
        var snapshot = new ResultSnapshot(competition, false,
            [new ResultGroup("Ж21", [Result(1, 1, 1000), Result(2, 2, 650), Result(3, 3, 580)]),
             new ResultGroup("Ч21", [Result(4, 1, 1000), Result(5, 2, 970), Result(6, 3, 810)])]);
        var club = Assert.Single(Assert.Single(TeamResults.Build(snapshot)).Teams);
        Assert.Equal(3780, club.Points);
        Assert.Equal([1L, 4L, 5L, 6L], Assert.IsType<long[]>(club.CountedParticipantIds));

        static IndividualResult Result(long id, int place, int points) => new($"Учасник {id}", "Компас", ReadoutStatus.Ok,
            TimeSpan.FromMinutes(20), place, Points: points) { ParticipantId = id };
    }

    [Fact]
    public void RejectsFormulaWithRuntimeErrorBeforePublishing()
    {
        var store = new EventStore(DatabasePath);
        var (race, _) = CreateCompetition(store);
        var invalid = ScoringToml.Parse("""
            schema_version = 1
            id = "invalid"
            type = "individual"
            name = "Тест"
            [points]
            formula = "100 / ([place] - 1)"
            """);
        Assert.Contains("Ділення на нуль", store.CompareScoring(race, new AppliedScoringRules(invalid, null))!.Value.After.ScoringError);
        Assert.Throws<RegistrationException>(() => store.ApplyScoringRules(race, new AppliedScoringRules(invalid, null)));
        Assert.Null(store.GetAppliedScoringRules(race));
    }

    [AvaloniaFact]
    public async Task PastedRuleCanBePreviewedSavedSelectedAndCopied()
    {
        var store = new EventStore(DatabasePath);
        var (race, _) = CreateCompetition(store);
        store.SetResultScoring(race, ResultScoring.ThousandPoints);
        var competition = store.GetCompetitions().Single();
        var parent = new Window();
        parent.Show();
        try
        {
            var scoring = new ResultScoringDialog(store, competition);
            _ = scoring.ShowDialog(parent);
            Click(scoring, "ManageRulesButton");
            var library = Assert.Single(scoring.OwnedWindows.OfType<ScoringLibraryDialog>());
            var clipboard = library.Clipboard!;
            await clipboard.SetTextAsync("""
                schema_version = 1
                id = "first-club"
                name = "Один від клубу"
                type = "team"
                take = 1
                """);
            Click(library, "PasteToml");
            await Flush();
            var editor = Assert.Single(library.OwnedWindows.OfType<ScoringRuleEditor>());
            Click(editor, "SaveRule");
            await Flush();
            Assert.Empty(library.OwnedWindows.OfType<ScoringRuleEditor>());
            Click(library, "CopyToml");
            Assert.Equal("first-club", ScoringToml.Parse((await clipboard.TryGetTextAsync())!).Id);
            library.Close();
            await Flush();

            scoring.FindControl<ComboBox>("TeamMethod")!.SelectedItem = "Один від клубу";
            Click(scoring, "PreviewScoring");
            var preview = Assert.Single(scoring.OwnedWindows.OfType<ScoringPreviewDialog>());
            var result = Assert.Single(preview.FindControl<DataGrid>("Teams")!.ItemsSource!.Cast<TeamScoringPreview>());
            Assert.Equal(1000, result.After);
            Assert.Contains("Лис Олена", result.Counted);
            preview.Close();
            await Flush();
            Click(scoring, "SaveScoring");
            Assert.Equal("first-club", store.GetAppliedScoringRules(race)!.Team!.Id);
        }
        finally
        {
            parent.Close();
        }

        static void Click(Window window, string name) =>
            window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        static async Task Flush() => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    private static (long Race, RaceClass Group) CreateCompetition(EventStore store)
    {
        var race = store.AddCompetition("Змагання", DateOnly.FromDateTime(Start.DateTime));
        store.AddClass(race, "Ж 5–6", store.AddCourse(race, "Дистанція", "31"));
        store.AddParticipants(race, [new ParticipantRow { FamilyName = "Лис", GivenName = "Олена",
            ClassName = "Ж 5–6", Club = "Компас", Chip = "801" }]);
        store.AddReadout(race, new CardReadoutInput(801, Start.AddMinutes(22), Start, Start.AddMinutes(20),
            [new(31, Start.AddMinutes(10))]));
        return (race, store.GetClasses(race).Single());
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
