using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MigraDoc.DocumentObjectModel.Tables;
using PunchDesk.Data;
using PunchDesk.Reports;
using PunchDesk.Views;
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

    [AvaloniaFact]
    public async Task GroupEditorPreviewsAutomaticCategoryAndSavesOverridesForResultsAndPdf()
    {
        var directory = Directory.CreateTempSubdirectory("punchdesk-team-category-");
        var database = Path.Combine(directory.FullName, "test.db");
        var store = new EventStore(database);
        var start = new DateTimeOffset(2027, 4, 17, 10, 0, 0, TimeSpan.Zero);
        var race = store.AddCompetition("Весняний старт", DateOnly.FromDateTime(start.DateTime));
        store.AddCourse(race, "Коротка", "31");
        var course = Assert.Single(store.GetCourses(race));
        store.AddClass(race, "Ж5–6", course.Id);
        store.AddParticipants(race, [new() { FamilyName = "Коваль", GivenName = "Ірина", ClassName = "Ж5–6", Club = "Ліцей", Chip = "100" }]);
        store.AddReadout(race, new CardReadoutInput(100, start.AddMinutes(12), start, start.AddMinutes(10), [new(31, start.AddMinutes(4))]));
        store.SetResultScoring(race, ResultScoring.SideBySide, TeamScoring.SideBySide);
        var window = new MainWindow(store);
        window.Show();
        try
        {
            window.FindControl<Button>("ClassesNav")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await FlushUi();
            AssertCategoryText("5–9 класи · Автоматично");
            var editor = OpenEditor();
            var categories = editor.FindControl<ComboBox>("TeamCategoryInput")!;
            var hint = editor.FindControl<TextBlock>("TeamCategoryHint")!;
            var name = editor.FindControl<TextBox>("NameInput")!;
            Assert.Equal("Автоматично", categories.SelectedItem);
            Assert.Contains("5–9 класи", hint.Text);
            name.Text = "Ж11–12";
            await FlushUi();
            Assert.Contains("9–12 класи", hint.Text);
            categories.SelectedItem = "Пліч-о-пліч · 5–9 класи";
            name.Text = "Довільна назва";
            await FlushUi();
            Assert.Equal("Вибрано вручну — 5–9 класи.", hint.Text);
            Save(editor);
            await FlushUi();
            AssertCategoryText("5–9 класи · Вручну");

            var reopened = new EventStore(database);
            var saved = Assert.Single(reopened.GetClasses(race));
            Assert.Equal(TeamCategory.SchoolJunior, saved.TeamCategory);
            Assert.Equal(saved, reopened.GetClassRemoval(race, saved.Id).Group);
            Assert.Equal(saved, Assert.Single(reopened.GetCourseRemoval(race, course.Id).Groups));
            var report = IndividualResultsReport.From(reopened.GetResults(race)!);
            Assert.Equal("Довільна назва", Assert.Single(report.Groups).Name);
            Assert.Equal("5–9 класи", Assert.Single(report.TeamGroups).Name);
            Assert.Equal(2, ResultsPdf.CreateDocument(report).Sections[0].Elements.OfType<Table>().Count());

            editor = OpenEditor();
            categories = editor.FindControl<ComboBox>("TeamCategoryInput")!;
            Assert.Equal("Пліч-о-пліч · 5–9 класи", categories.SelectedItem);
            categories.SelectedItem = "Поза командним заліком";
            Save(editor);
            await FlushUi();
            AssertCategoryText("Поза командним заліком · Вручну");
            report = IndividualResultsReport.From(reopened.GetResults(race)!);
            Assert.Single(Assert.Single(report.Groups).Rows);
            Assert.Empty(report.TeamGroups);
            Assert.Single(ResultsPdf.CreateDocument(report).Sections[0].Elements.OfType<Table>());
        }
        finally
        {
            window.Close();
            directory.Delete(recursive: true);
        }

        RaceClassDialog OpenEditor()
        {
            var edit = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                button => button.Tag is RaceClass && AutomationProperties.GetName(button) == "Редагувати");
            edit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            return Assert.Single(window.OwnedWindows.OfType<RaceClassDialog>());
        }

        void AssertCategoryText(string text) => Assert.Contains(
            window.FindControl<ItemsControl>("ClassList")!.GetVisualDescendants().OfType<TextBlock>(), label => label.Text == text);

        static void Save(RaceClassDialog editor) => editor.FindControl<Button>("SaveButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        static async Task FlushUi() => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    private static ResultSnapshot Snapshot(TeamScoring scoring, params ResultGroup[] groups) =>
        new(new Competition(1, "Старт", new DateOnly(2027, 4, 17)) { TeamScoring = scoring }, false, groups);

    private static IEnumerable<IndividualResult> Rows(string team, params int[] places) =>
        places.Select(place => new IndividualResult($"Учасник {place}", team, ReadoutStatus.Ok, TimeSpan.FromMinutes(20), Place: place));
}
