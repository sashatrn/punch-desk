using System.Net;
using System.Net.ServerSentEvents;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using PdfSharp.Pdf.IO;
using PunchDesk.Data;
using PunchDesk.LiveResults;
using PunchDesk.Reports;
using PunchDesk.Views;
using Xunit;

namespace PunchDesk.Tests;

public sealed class LiveResultsTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("punchdesk-results-");
    private static readonly DateOnly RaceDate = new(2027, 4, 17);
    private static readonly DateTimeOffset Start = new(2027, 4, 17, 11, 0, 0, TimeSpan.FromHours(3));
    private string DatabasePath => Path.Combine(_directory.FullName, "test.db");

    [Fact]
    public void MigratesExistingCompetitionsAndPersistsTheScoringRulePerCompetition()
    {
        var store = new EventStore(DatabasePath);
        var first = store.AddCompetition("Перший старт", RaceDate);
        var second = store.AddTestCompetition("Другий старт", RaceDate);
        store.RememberCompetition(second);

        using (var connection = new SqliteConnection($"Data Source={DatabasePath}"))
        {
            connection.Open();
            connection.CreateCollation("UNICODE_NOCASE", StringComparer.OrdinalIgnoreCase.Compare);
            using var command = connection.CreateCommand();
            command.CommandText = """
                ALTER TABLE competitions DROP COLUMN result_scoring;
                ALTER TABLE competitions DROP COLUMN team_scoring;
                ALTER TABLE race_classes DROP COLUMN team_category;
                """;
            command.ExecuteNonQuery();
        }

        store = new EventStore(DatabasePath);
        Assert.All(store.GetCompetitions(), race => Assert.Equal(ResultScoring.None, race.Scoring));
        Assert.All(store.GetCompetitions(), race => Assert.Equal(TeamScoring.None, race.TeamScoring));
        Assert.All(store.GetClasses(second), group => Assert.Equal(TeamCategory.Automatic, group.TeamCategory));
        store.SetResultScoring(second, ResultScoring.ThousandPoints);
        store = new EventStore(DatabasePath);
        Assert.Equal(ResultScoring.ThousandPoints, Assert.Single(store.GetRecentCompetitions()).Scoring);
        Assert.Equal(ResultScoring.None, store.GetResults(first)!.Competition.Scoring);
        Assert.True(store.GetResults(second)!.Competition.IsTest);
    }

    [Fact]
    public void ResultsChooseLatestReadoutRegardlessOfStatusAndRankEachClassIndependently()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateCompetition(store);
        store.SetResultScoring(competition, ResultScoring.ThousandPoints);
        store.AddReadout(competition, Readout(101, minutes: 27));
        store.AddReadout(competition, Readout(101, minutes: 20) with { ReceivedAt = Start.AddHours(1) });
        store.AddReadout(competition, Readout(102, minutes: 20));
        store.AddReadout(competition, Readout(103, minutes: 25));
        store.AddReadout(competition, Readout(104, minutes: 5));
        store.AddReadout(competition, Readout(105, minutes: 0));
        store.AddReadout(competition, Readout(106, minutes: 15) with { Finish = null });

        var results = store.GetResults(competition)!;
        var first = Assert.Single(results.Groups, group => group.Name == "Ж21").Rows;
        Assert.Equal([1, 1, 3, null, null], first.Select(row => row.Place));
        Assert.Equal([1000, 1000, 800, null, null], first.Select(row => row.Points));
        Assert.Equal(TimeSpan.FromMinutes(20), Assert.Single(first, row => row.Name == "Коваль Ірина").Elapsed);
        Assert.Equal(TimeSpan.FromMinutes(5), first[2].Behind);
        Assert.Equal(ReadoutStatus.InvalidTime, Assert.Single(first, row => row.Name.StartsWith("Нечай")).Status);
        Assert.Equal(ReadoutStatus.Incomplete, Assert.Single(first, row => row.Name.StartsWith("Ткач")).Status);
        var second = Assert.Single(Assert.Single(results.Groups, group => group.Name == "Ж35").Rows);
        Assert.Equal(1, second.Place);
        Assert.Equal(1000, second.Points);

        store.AddReadout(competition, Readout(101, minutes: 15, missingControl: true) with { ReceivedAt = Start.AddHours(2) });
        var updated = Assert.Single(store.GetResults(competition)!.Groups, group => group.Name == "Ж21").Rows;
        var latest = Assert.Single(updated, row => row.Name == "Коваль Ірина");
        Assert.Equal(ReadoutStatus.CourseError, latest.Status);
        Assert.Equal(TimeSpan.FromMinutes(15), latest.Elapsed);
        Assert.Null(latest.Place);
        Assert.Null(latest.Points);
        Assert.Equal([1, 2], updated.Where(row => row.Place.HasValue).Select(row => row.Place));
    }

    [AvaloniaFact]
    public async Task ResultsMenuSavesAndReopensTheSelectedScoringMode()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateCompetition(store);
        var group = Assert.Single(store.GetClasses(competition), item => item.Name == "Ж21");
        store.UpdateClass(competition, group.Id, group.Name, group.CourseId, TeamCategory.SchoolJunior);
        var window = new MainWindow(store);
        window.Show();
        try
        {
            window.FindControl<Button>("ClassesNav")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Equal("Командний залік · Вимкнено", window.FindControl<TextBlock>("ClassTeamMethod")!.Text);
            var categoryColumn = Assert.Single(window.FindControl<DataGrid>("ClassesGrid")!.Columns,
                column => Equals(column.ColumnKey, "team-category"));
            Assert.False(categoryColumn.IsVisible);

            OpenScoringDialog(window);
            var dialog = Assert.Single(window.OwnedWindows.OfType<ResultScoringDialog>());
            var choices = Assert.IsType<ComboBox>(dialog.FindControl<ComboBox>("Scoring"));
            var teams = Assert.IsType<ComboBox>(dialog.FindControl<ComboBox>("TeamMethod"));
            Assert.Equal(0, choices.SelectedIndex);
            Assert.Equal(0, teams.SelectedIndex);
            Assert.Equal("Вимкнено", teams.SelectedItem);
            choices.SelectedItem = "Пліч-о-пліч";
            teams.SelectedItem = "Військовий";
            Assert.Contains("100, 95, 90", dialog.FindControl<TextBlock>("ScoringDescription")!.Text);
            Assert.Contains("ВВНЗ і ЗСУ", dialog.FindControl<TextBlock>("TeamDescription")!.Text);
            dialog.FindControl<Button>("SaveScoring")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Equal(ResultScoring.SideBySide, store.GetResults(competition)!.Competition.Scoring);
            Assert.Equal(TeamScoring.Military, new EventStore(DatabasePath).GetResults(competition)!.Competition.TeamScoring);
            Assert.Equal("Командний залік · Військовий", window.FindControl<TextBlock>("ClassTeamMethod")!.Text);
            Assert.True(categoryColumn.IsVisible);
            AssertCategoryText("Загальний залік · Автоматично", "Загальний залік · Автоматично · Вручну для «Пліч-о-пліч» — 5–9 класи");

            OpenScoringDialog(window);
            var reopened = Assert.Single(window.OwnedWindows.OfType<ResultScoringDialog>());
            Assert.Equal("Пліч-о-пліч", reopened.FindControl<ComboBox>("Scoring")!.SelectedItem);
            Assert.Equal("Військовий", reopened.FindControl<ComboBox>("TeamMethod")!.SelectedItem);
            reopened.FindControl<ComboBox>("TeamMethod")!.SelectedItem = "Вимкнено";
            reopened.FindControl<Button>("SaveScoring")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.False(categoryColumn.IsVisible);
            Assert.Equal(TeamCategory.SchoolJunior, store.GetClasses(competition).Single(item => item.Id == group.Id).TeamCategory);

            OpenScoringDialog(window);
            var enable = Assert.Single(window.OwnedWindows.OfType<ResultScoringDialog>());
            enable.FindControl<ComboBox>("TeamMethod")!.SelectedItem = "Пліч-о-пліч";
            enable.FindControl<Button>("SaveScoring")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.True(categoryColumn.IsVisible);
            AssertCategoryText("5–9 класи · Вручну", "5–9 класи · Вручну");
        }
        finally
        {
            window.Close();
        }

        void AssertCategoryText(string text, string details) => Assert.Contains(
            window.FindControl<DataGrid>("ClassesGrid")!.GetVisualDescendants().OfType<TextBlock>(),
            label => label.Text == text && Equals(ToolTip.GetTip(label), details));
    }

    private static void OpenScoringDialog(MainWindow window, string header = "Нарахування балів…")
    {
        if (NativeMenu.GetMenu(window) is not { } menu)
        {
            window.FindControl<MenuItem>("ResultScoringMenu")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            return;
        }

        var results = Assert.Single(menu.Items.OfType<NativeMenuItem>(), item => item.Header == "Результати");
        var scoring = Assert.Single(results.Menu!.Items.OfType<NativeMenuItem>(), item => item.Header == header);
        Assert.True(scoring.IsEnabled);
        ((INativeMenuItemExporterEventsImplBridge)scoring).RaiseClicked();
    }

    [Fact]
    public async Task OpenWebReportStreamsReadoutScoringLinkDeletionRestorationAndRollback()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateCompetition(store);
        await using var server = await LiveResultsServer.StartAsync(store);
        using var client = new HttpClient { BaseAddress = server.GetAddress(competition) };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        Assert.Equal("127.0.0.1", client.BaseAddress.Host);
        Assert.Contains("Живі результати", await client.GetStringAsync("", token));
        Assert.Contains("new EventSource", await client.GetStringAsync("/assets/results.js", token));
        Assert.Contains("iof-reports", await client.GetStringAsync("/assets/results.css", token));
        using (var request = new HttpRequestMessage(HttpMethod.Get, "events"))
        {
            request.Headers.Host = "example.org";
            using var reply = await client.SendAsync(request, token);
            Assert.Equal(HttpStatusCode.BadRequest, reply.StatusCode);
        }

        using var streamResponse = await client.GetAsync("events", HttpCompletionOption.ResponseHeadersRead, token);
        streamResponse.EnsureSuccessStatusCode();
        Assert.Equal("text/event-stream", streamResponse.Content.Headers.ContentType?.MediaType);
        await using var stream = await streamResponse.Content.ReadAsStreamAsync(token);
        await using var updates = SseParser.Create(stream).EnumerateAsync(token).GetAsyncEnumerator(token);
        var before = await NextStandings(updates);
        Assert.Empty(before.GetProperty("groups").EnumerateArray());
        Assert.False(before.GetProperty("showPoints").GetBoolean());

        var (run, _) = store.StartReadoutSimulation(competition, Readout(101, minutes: 25));
        var first = await NextStandings(updates);
        Assert.Equal(1, first.GetProperty("groups")[0].GetProperty("rows")[0].GetProperty("place").GetInt32());
        Assert.True(first.GetProperty("simulated").GetBoolean());

        store.SetResultScoring(competition, ResultScoring.ThousandPoints);
        var scored = await NextStandings(updates);
        Assert.True(scored.GetProperty("showPoints").GetBoolean());
        Assert.Equal(1000, scored.GetProperty("groups")[0].GetProperty("rows")[0].GetProperty("points").GetInt32());

        store.AddSimulatedReadout(competition, run, Readout(102, minutes: 20));
        var leaderChanged = await NextStandings(updates);
        Assert.Equal("Савчук Олена", leaderChanged.GetProperty("groups")[0].GetProperty("rows")[0].GetProperty("name").GetString());
        store.AddSimulatedReadout(competition, run, Readout(103, minutes: 18, missingControl: true));
        var changed = await NextStandings(updates);
        var rows = Assert.Single(changed.GetProperty("groups").EnumerateArray()).GetProperty("rows");
        Assert.Equal(3, rows.GetArrayLength());
        Assert.Equal("Савчук Олена", rows[0].GetProperty("name").GetString());
        Assert.Equal(1000, rows[0].GetProperty("points").GetInt32());
        Assert.Equal(2, rows[1].GetProperty("place").GetInt32());
        Assert.Equal("+05:00", rows[1].GetProperty("behind").GetString());
        Assert.Equal(800, rows[1].GetProperty("points").GetInt32());
        Assert.Equal("Помилки на дистанції", rows[2].GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, rows[2].GetProperty("place").ValueKind);
        Assert.Equal(JsonValueKind.Null, rows[2].GetProperty("points").ValueKind);

        var unknown = store.AddSimulatedReadout(competition, run, Readout(900, minutes: 10), useUnregisteredChip: true);
        Assert.Single((await NextStandings(updates)).GetProperty("groups").EnumerateArray());
        var participant = Assert.Single(store.GetParticipants(competition), row => row.Chip == "104");
        store.AssignReadoutChip(competition, unknown, participant.Id, previousChip: 104);
        var linked = (await NextStandings(updates)).GetProperty("groups")[1].GetProperty("rows");
        Assert.Equal("Петренко Ганна", Assert.Single(linked.EnumerateArray()).GetProperty("name").GetString());

        var realReadout = Readout(102, minutes: 21) with { Finish = Start.AddMinutes(21).AddMilliseconds(500) };
        var realReadoutId = store.AddReadout(competition, realReadout);
        var realAdded = (await NextStandings(updates)).GetProperty("groups")[0].GetProperty("rows");
        Assert.Equal("21:01", realAdded[0].GetProperty("time").GetString());
        Assert.Equal("OK", realAdded[0].GetProperty("status").GetString());
        Assert.Equal(4, store.RollbackSimulatedReadouts(competition));
        var rollback = await NextStandings(updates);
        Assert.False(rollback.GetProperty("simulated").GetBoolean());
        var real = Assert.Single(rollback.GetProperty("groups")[0].GetProperty("rows").EnumerateArray());
        Assert.Equal("21:01", real.GetProperty("time").GetString());
        Assert.Equal("Савчук Олена", real.GetProperty("name").GetString());

        store.SetReadoutDeleted(competition, realReadoutId, deleted: true);
        Assert.Empty((await NextStandings(updates)).GetProperty("groups").EnumerateArray());
        store.SetReadoutDeleted(competition, realReadoutId, deleted: false);
        var restored = (await NextStandings(updates)).GetProperty("groups")[0].GetProperty("rows");
        Assert.Equal("21:01", Assert.Single(restored.EnumerateArray()).GetProperty("time").GetString());

        streamResponse.Dispose();
        store.SetResultScoring(competition, ResultScoring.None);
        using var reconnected = await client.GetAsync("events", HttpCompletionOption.ResponseHeadersRead, token);
        reconnected.EnsureSuccessStatusCode();
        await using var reconnectedStream = await reconnected.Content.ReadAsStreamAsync(token);
        await using var reconnectedUpdates = SseParser.Create(reconnectedStream).EnumerateAsync(token).GetAsyncEnumerator(token);
        var current = await NextStandings(reconnectedUpdates);
        Assert.False(current.GetProperty("showPoints").GetBoolean());
        Assert.Single(current.GetProperty("groups")[0].GetProperty("rows").EnumerateArray());

        var newcomer = store.AddReadout(competition, Readout(901, minutes: 18));
        Assert.Single((await NextStandings(reconnectedUpdates)).GetProperty("groups")[0].GetProperty("rows").EnumerateArray());
        store.AddParticipantForReadout(competition, newcomer,
            new ParticipantRow { FamilyName = "Шевченко", GivenName = "Анна", ClassName = "Ж21" });
        var withNewcomer = (await NextStandings(reconnectedUpdates)).GetProperty("groups")[0].GetProperty("rows");
        Assert.Equal(2, withNewcomer.GetArrayLength());
        Assert.Equal("Шевченко Анна", withNewcomer[0].GetProperty("name").GetString());
        Assert.Equal("OK", withNewcomer[0].GetProperty("status").GetString());

        store.SetResultScoring(competition, ResultScoring.SideBySide, TeamScoring.Military);
        var teamSnapshot = await NextStandings(reconnectedUpdates);
        Assert.True(teamSnapshot.GetProperty("showPoints").GetBoolean());
        Assert.Equal(100, teamSnapshot.GetProperty("groups")[0].GetProperty("rows")[0].GetProperty("points").GetInt32());
        Assert.True(teamSnapshot.GetProperty("showTeamResults").GetBoolean());
        var teamGroup = Assert.Single(teamSnapshot.GetProperty("teamGroups").EnumerateArray());
        Assert.Equal("Загальний залік", teamGroup.GetProperty("name").GetString());
        var team = Assert.Single(teamGroup.GetProperty("teams").EnumerateArray());
        Assert.Equal("Січ", team.GetProperty("name").GetString());
        Assert.Equal(42, team.GetProperty("points").GetInt32());

        store.AddReadout(competition, Readout(102, minutes: 17) with { ReceivedAt = Start.AddHours(2) });
        var teamUpdated = Assert.Single((await NextStandings(reconnectedUpdates)).GetProperty("teamGroups").EnumerateArray());
        Assert.Equal(45, Assert.Single(teamUpdated.GetProperty("teams").EnumerateArray()).GetProperty("points").GetInt32());

        var group = Assert.Single(store.GetClasses(competition), item => item.Name == "Ж21");
        store.UpdateClass(competition, group.Id, group.Name, group.CourseId, TeamCategory.MilitaryAcademies);
        var manualSnapshot = await NextStandings(reconnectedUpdates);
        var manualGroup = Assert.Single(manualSnapshot.GetProperty("teamGroups").EnumerateArray());
        Assert.Equal("ВВНЗ", manualGroup.GetProperty("name").GetString());

        store.UpdateClass(competition, group.Id, group.Name, group.CourseId, TeamCategory.Excluded);
        var excludedSnapshot = await NextStandings(reconnectedUpdates);
        Assert.Empty(excludedSnapshot.GetProperty("teamGroups").EnumerateArray());
        Assert.Equal(2, excludedSnapshot.GetProperty("groups")[0].GetProperty("rows").GetArrayLength());

        store.SetResultScoring(competition, ResultScoring.Military, TeamScoring.None);
        var individualSnapshot = await NextStandings(reconnectedUpdates);
        Assert.False(individualSnapshot.GetProperty("showTeamResults").GetBoolean());
        Assert.Empty(individualSnapshot.GetProperty("teamGroups").EnumerateArray());
        Assert.Equal(45, individualSnapshot.GetProperty("groups")[0].GetProperty("rows")[0].GetProperty("points").GetInt32());

        store.AddReadout(competition, Readout(103, minutes: 15, missingControl: true));
        var unplaced = (await NextStandings(reconnectedUpdates)).GetProperty("groups")[0].GetProperty("rows")[2];
        Assert.Equal(JsonValueKind.Null, unplaced.GetProperty("place").ValueKind);
        Assert.Equal(0, unplaced.GetProperty("points").GetInt32());
    }

    private static async Task<JsonElement> NextStandings(IAsyncEnumerator<SseItem<string>> updates)
    {
        Assert.True(await updates.MoveNextAsync());
        using var document = JsonDocument.Parse(updates.Current.Data);
        return document.RootElement.Clone();
    }

    [Fact]
    public async Task ClassicCourseCutoffIsSharedByLiveStandingsAndThePdf()
    {
        var store = new EventStore(DatabasePath);
        var race = store.AddCompetition("Класичний старт", RaceDate);
        var course = store.AddCourse(race, "Коротка", "31 42", new CourseTimeLimit(45));
        var unlimited = store.AddCourse(race, "Довга", "31 42");
        store.AddClass(race, "Ч21", course);
        store.AddClass(race, "Ж21", unlimited);
        store.AddParticipants(race,
        [
            new() { FamilyName = "Коваль", GivenName = "Іван", ClassName = "Ч21", Chip = "101" },
            new() { FamilyName = "Гнатюк", GivenName = "Петро", ClassName = "Ч21", Chip = "102" },
            new() { FamilyName = "Савчук", GivenName = "Олена", ClassName = "Ж21", Chip = "103" }
        ]);
        var samples = ReadoutSimulation.CreateSamples(store.GetCourses(race), store.GetClasses(race), store.GetParticipants(race), new Random(0))
            .Where(sample => !sample.UseUnregisteredChip).ToDictionary(sample => sample.Chip);
        var (run, _) = store.StartReadoutSimulation(race, samples[101].CreateReadout(Start.AddHours(2), 6));
        var late = samples[102].CreateReadout(Start.AddHours(2).AddSeconds(1), 7);
        store.AddSimulatedReadout(race, run, late);
        store.AddSimulatedReadout(race, run, late with { Chip = 103 });

        await using var server = await LiveResultsServer.StartAsync(store);
        using var client = new HttpClient { BaseAddress = server.GetAddress(race) };
        var token = TestContext.Current.CancellationToken;
        using var response = await client.GetAsync("events", HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        await using var updates = SseParser.Create(stream).EnumerateAsync(token).GetAsyncEnumerator(token);

        var groups = (await NextStandings(updates)).GetProperty("groups");
        var limited = Assert.Single(groups.EnumerateArray(), group => group.GetProperty("name").GetString() == "Ч21");
        Assert.Equal(45, limited.GetProperty("timeLimitMinutes").GetInt32());
        Assert.Equal("0:45", limited.GetProperty("timeLimit").GetString());
        var rows = limited.GetProperty("rows");
        Assert.Equal("45:00", rows[0].GetProperty("time").GetString());
        Assert.Equal(1, rows[0].GetProperty("place").GetInt32());
        Assert.Equal("45:01", rows[1].GetProperty("time").GetString());
        Assert.Equal("Перевищення часу", rows[1].GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("place").ValueKind);
        var noLimit = Assert.Single(groups.EnumerateArray(), group => group.GetProperty("name").GetString() == "Ж21");
        Assert.Equal("OK", noLimit.GetProperty("rows")[0].GetProperty("status").GetString());
        Assert.Equal(1, noLimit.GetProperty("rows")[0].GetProperty("place").GetInt32());

        var report = StageResultsReport.From(store.GetResults(race)!);
        var table = Assert.Single(ResultsPdf.CreateDocument(report).Sections[0].Elements.OfType<Table>(),
            item => CellText(item.Rows[0].Cells[0]) == "Ч21 · Ліміт 0:45 год");
        Assert.Equal("1", CellText(table.Rows[2].Cells[0]));
        Assert.Equal("-", CellText(table.Rows[3].Cells[0]));
        Assert.Equal("Перевищення часу", CellText(table.Rows[3].Cells[5]));
        using var pdf = PdfReader.Open(new MemoryStream(ResultsPdf.Create(report)), PdfDocumentOpenMode.Import);
        Assert.Equal(1, pdf.PageCount);

        store.UpdateCourse(race, course, "Коротка", "31 42", new CourseTimeLimit(null));
        var updated = (await NextStandings(updates)).GetProperty("groups");
        var formerlyLimited = Assert.Single(updated.EnumerateArray(), group => group.GetProperty("name").GetString() == "Ч21");
        Assert.Equal(2, formerlyLimited.GetProperty("rows")[1].GetProperty("place").GetInt32());

        static string CellText(Cell cell) => string.Concat(cell.Elements.OfType<Paragraph>()
            .SelectMany(paragraph => paragraph.Elements.OfType<Text>()).Select(text => text.Content));
    }

    [Fact]
    public async Task RogaineSimulationStreamsTheSameRankAndScoreAsThePdf()
    {
        var store = new EventStore(DatabasePath);
        var race = store.AddCompetition("Тестовий рогейн", RaceDate, isRogaine: true);
        var course = store.AddCourse(race, "КП рогейну", "31 42", new CourseTimeLimit(45));
        store.AddClass(race, "Відкрита", course);
        store.AddParticipants(race, Enumerable.Range(101, 8).Select(chip => new ParticipantRow
        {
            FamilyName = $"Учасник {chip}", GivenName = "Тест", Chip = chip.ToString(), ClassName = "Відкрита"
        }).ToArray());
        var rules = new RogaineRules(60, 3, MaxOvertimeMinutes: 10);
        var points = new Dictionary<int, int> { [31] = 10, [42] = 20 };
        store.SetRogaineRules(race, rules);
        foreach (var point in store.GetControlPoints(race))
            store.UpdateControlPoint(race, point, points[point.Code!.Value]);
        store.RememberCompetition(race);
        store = new EventStore(DatabasePath);
        Assert.Equal(rules, Assert.Single(store.GetRecentCompetitions()).Rogaine);
        Assert.Equal(45, Assert.Single(store.GetCourses(race)).TimeLimitMinutes);
        Assert.Equal(points.OrderBy(item => item.Key), store.GetRogainePoints(race));
        Assert.Throws<RegistrationException>(() => store.AddStage(race, "Другий день", RaceDate.AddDays(1)));
        Assert.Single(store.GetStages(race));

        await using var server = await LiveResultsServer.StartAsync(store);
        using var client = new HttpClient { BaseAddress = server.GetAddress(race) };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        using var response = await client.GetAsync("events", HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        await using var updates = SseParser.Create(stream).EnumerateAsync(token).GetAsyncEnumerator(token);
        var empty = await NextStandings(updates);
        Assert.Empty(empty.GetProperty("groups").EnumerateArray());
        Assert.Contains("Ліміт 1:00 год", empty.GetProperty("rogaineRules").GetString());
        Assert.Contains("Допустиме перевищення 10 хв", empty.GetProperty("rogaineRules").GetString());
        var samples = ReadoutSimulation.CreateSamples(store.GetCourses(race), store.GetClasses(race), store.GetParticipants(race), new Random(0))
            .Where(sample => !sample.UseUnregisteredChip).ToDictionary(sample => sample.Chip);

        var full = Simulate(101, 0);
        Assert.Equal([42, 31], full.Punches.Select(punch => punch.Code));
        var (run, _) = store.StartReadoutSimulation(race, full);
        var live = await NextStandings(updates);
        Assert.True(live.GetProperty("simulated").GetBoolean());
        Assert.Equal(30, live.GetProperty("groups")[0].GetProperty("rows")[0].GetProperty("net").GetInt64());

        var repeated = Simulate(103, 2);
        Assert.Equal([42, 31, 42], repeated.Punches.Select(punch => punch.Code));
        var unexpected = Simulate(104, 3);
        Assert.Equal(3, unexpected.Punches.Count);
        foreach (var input in new[] { Simulate(102, 1), repeated, unexpected, Simulate(105, 4), Simulate(106, 8), Simulate(107, 6), Simulate(108, 7) })
        {
            store.AddSimulatedReadout(race, run, input);
            live = await NextStandings(updates);
        }

        var group = live.GetProperty("groups")[0];
        Assert.Equal(45, group.GetProperty("timeLimitMinutes").GetInt32());
        Assert.Equal("0:45", group.GetProperty("timeLimit").GetString());
        var rows = group.GetProperty("rows");
        Assert.Equal([1, 1, 3, 4, 5, 6, null, null], rows.EnumerateArray().Select(row => Number(row, "place")));
        Assert.Equal([30, 30, 30, 30, 20, 30, null, null], rows.EnumerateArray().Select(row => Number(row, "collected")));
        Assert.Equal([0, 0, 3, 6, 0, 30, null, null], rows.EnumerateArray().Select(row => Number(row, "penalty")));
        Assert.Equal([30, 30, 27, 24, 20, 0, null, null], rows.EnumerateArray().Select(row => Number(row, "net")));
        Assert.Equal("OK", rows[4].GetProperty("status").GetString());
        Assert.Equal("55:00", rows[5].GetProperty("time").GetString());
        Assert.Equal("Понад ліміт", rows[5].GetProperty("status").GetString());
        Assert.Equal("Неповна зчитка", rows[6].GetProperty("status").GetString());
        Assert.Equal("55:01", rows[7].GetProperty("time").GetString());
        Assert.Equal("Перевищення часу", rows[7].GetProperty("status").GetString());
        AssertPdfMatches(rows);

        store.SetRogaineRules(race, rules with { PenaltyPerMinute = 20, MaxOvertimeMinutes = 11 });
        var changed = (await NextStandings(updates)).GetProperty("groups")[0].GetProperty("rows");
        Assert.Equal([30, 30, 20, 10, 0, 0, 0, null], changed.EnumerateArray().Select(row => Number(row, "net")));
        Assert.Equal(7, Number(changed[6], "place"));
        Assert.Equal("55:01", changed[6].GetProperty("time").GetString());
        AssertPdfMatches(changed);

        store.UpdateCourse(race, course, "КП рогейну", "31 42", new CourseTimeLimit(null));
        var inherited = (await NextStandings(updates)).GetProperty("groups")[0];
        Assert.Equal(JsonValueKind.Null, inherited.GetProperty("timeLimitMinutes").ValueKind);
        var formerLate = Assert.Single(inherited.GetProperty("rows").EnumerateArray(), row => row.GetProperty("time").GetString() == "55:01");
        Assert.Equal("OK", formerLate.GetProperty("status").GetString());
        Assert.Equal(0, Number(formerLate, "penalty"));

        store.UpdateControlPoint(race, Assert.Single(store.GetControlPoints(race), point => point.Code == 42), 0);
        var rescored = (await NextStandings(updates)).GetProperty("groups")[0].GetProperty("rows");
        Assert.Equal(10, Number(rescored[0], "collected"));
        Assert.Equal(10, Number(rescored[0], "net"));

        Assert.Equal(8, store.RollbackSimulatedReadouts(race));
        Assert.Empty((await NextStandings(updates)).GetProperty("groups").EnumerateArray());

        CardReadoutInput Simulate(int chip, int sequence) => samples[chip]
            .CreateReadout(Start.AddHours(3).AddSeconds(sequence), sequence, rules);

        static int? Number(JsonElement row, string property) => row.GetProperty(property).ValueKind == JsonValueKind.Null
            ? null : row.GetProperty(property).GetInt32();

        void AssertPdfMatches(JsonElement liveRows)
        {
            var report = StageResultsReport.From(store.GetResults(race)!);
            var table = Assert.Single(ResultsPdf.CreateDocument(report).Sections[0].Elements.OfType<Table>());
            Assert.Contains("Ліміт 0:45 год", CellText(table.Rows[0].Cells[0]));
            string[] properties = ["place", "name", "club", "time", "collected", "penalty", "net", "status"];
            Assert.Equal(liveRows.GetArrayLength() + 2, table.Rows.Count);
            for (var index = 0; index < liveRows.GetArrayLength(); index++)
            {
                var expected = properties.Select(property => liveRows[index].GetProperty(property).ToString())
                    .Select(value => string.IsNullOrEmpty(value) ? "-" : value);
                var cells = table.Rows[index + 2].Cells.OfType<Cell>();
                Assert.Equal(expected, cells.Select(CellText));
            }
            using var pdf = PdfReader.Open(new MemoryStream(ResultsPdf.Create(report)), PdfDocumentOpenMode.Import);
            Assert.Equal(1, pdf.PageCount);
        }

        static string CellText(Cell cell) => string.Concat(cell.Elements.OfType<Paragraph>()
            .SelectMany(paragraph => paragraph.Elements.OfType<Text>()).Select(text => text.Content));
    }

    [Fact]
    public async Task TeamRogaineSimulationKeepsLiveStandingsAndPdfInSyncAcrossTheControlIntervalBoundary()
    {
        var store = new EventStore(DatabasePath);
        var race = store.AddCompetition("Командний рогейн", RaceDate, CompetitionFormat.TeamRogaine);
        var course = store.AddCourse(race, "Дистанція", "41 57", new CourseTimeLimit(45));
        var open = store.AddClass(race, "Відкрита", course);
        var juniors = store.AddClass(race, "Юніори", course);
        store.AddParticipants(race, Enumerable.Range(1, 7).Select(index => new ParticipantRow
        {
            FamilyName = $"Тест {index}", GivenName = "Учасник", ClassName = index <= 5 ? "Відкрита" : "Юніори",
            Chip = (1000 + index).ToString()
        }).ToArray());
        var ids = store.GetParticipants(race).ToDictionary(item => int.Parse(item.Chip!), item => item.Id);
        var intervalTeam = store.SaveRogaineTeam(race, null, 1, "Обрій", open, [ids[1001], ids[1002]]);
        store.SaveRogaineTeam(race, null, 2, "Компаси", open, [ids[1003]]);
        store.SaveRogaineTeam(race, null, 3, "Стежка", open, [ids[1004]]);
        store.SaveRogaineTeam(race, null, 4, "Тур", open, [ids[1005]]);
        store.SaveRogaineTeam(race, null, 5, "Маяк", juniors, [ids[1006]]);
        store.SaveRogaineTeam(race, null, 6, "Сова", juniors, [ids[1007]]);
        var time = new TimeOnly(10, 0);
        store.SetTeamRogaineStart(race, time);
        var start = TeamRogaineResults.ResolveStart(RaceDate, time)!.Value;
        var rules = new RogaineRules(60, 2, MaxOvertimeMinutes: 5);
        store.SetRogaineRules(race, rules);
        foreach (var point in store.GetControlPoints(race))
            store.UpdateControlPoint(race, point, 10);

        await using var server = await LiveResultsServer.StartAsync(store);
        using var client = new HttpClient { BaseAddress = server.GetAddress(race) };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        using var response = await client.GetAsync("events", HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        await using var updates = SseParser.Create(stream).EnumerateAsync(token).GetAsyncEnumerator(token);

        var empty = await NextStandings(updates);
        Assert.True(empty.GetProperty("isTeamRogaine").GetBoolean());
        Assert.False(empty.GetProperty("showTeamResults").GetBoolean());
        Assert.False(empty.GetProperty("simulated").GetBoolean());
        var (run, _) = store.StartReadoutSimulation(race, Simulate(1001, 44 * 60, (41, 600), (57, 1200)));
        var waiting = await NextStandings(updates);
        var waitingRow = waiting.GetProperty("groups")[0].GetProperty("rows")[0];
        Assert.Equal("Очікує на зчитки", waitingRow.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, waitingRow.GetProperty("place").ValueKind);

        var live = waiting;
        foreach (var input in new[]
        {
            Simulate(1002, 46 * 60 + 1, (41, 660), (57, 1230), (57, 1261)),
            Simulate(1003, 40 * 60, (41, 600)),
            Simulate(1004, 40 * 60, (41, 600)),
            Simulate(1005, 50 * 60 + 1, (41, 600)),
            Simulate(1006, 50 * 60, (41, 600), (57, 1200))
        })
        {
            store.AddSimulatedReadout(race, run, input);
            live = await NextStandings(updates);
        }
        Assert.True(live.GetProperty("simulated").GetBoolean());
        Assert.Equal(16, live.GetProperty("groups")[0].GetProperty("rows")[0].GetProperty("net").GetInt32());
        AssertPdfMatches(live);

        store.SetRogaineRules(race, rules with { MaxTeamControlIntervalMinutes = 1 });
        var limited = await NextStandings(updates);
        Assert.Contains("Інтервал на КП до 1 хв", limited.GetProperty("rogaineRules").GetString());
        var groups = limited.GetProperty("groups");
        Assert.Equal(["Відкрита", "Юніори"], groups.EnumerateArray().Select(group => group.GetProperty("name").GetString()));
        Assert.Equal("0:45", groups[0].GetProperty("timeLimit").GetString());
        var rows = groups[0].GetProperty("rows");
        Assert.Equal(["1", "1", "3", ""], rows.EnumerateArray().Select(row => row.GetProperty("place").ToString()));
        var intervalRow = rows[2];
        Assert.Equal("№ 1 · Обрій", intervalRow.GetProperty("name").GetString());
        Assert.Equal(["Тест 1 Учасник", "Тест 2 Учасник"],
            intervalRow.GetProperty("members").EnumerateArray().Select(member => member.GetString()));
        Assert.Equal("46:01", intervalRow.GetProperty("time").GetString());
        Assert.Equal(10, intervalRow.GetProperty("collected").GetInt32());
        Assert.Equal(4, intervalRow.GetProperty("penalty").GetInt32());
        Assert.Equal(6, intervalRow.GetProperty("net").GetInt32());
        Assert.Equal("OK", intervalRow.GetProperty("status").GetString());
        Assert.Equal("50:01", rows[3].GetProperty("time").GetString());
        Assert.Equal("Перевищення часу", rows[3].GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, rows[3].GetProperty("net").ValueKind);
        var boundaryRow = groups[1].GetProperty("rows")[0];
        Assert.Equal(1, boundaryRow.GetProperty("place").GetInt32());
        Assert.Equal("50:00", boundaryRow.GetProperty("time").GetString());
        Assert.Equal("OK", boundaryRow.GetProperty("status").GetString());
        Assert.Equal(10, boundaryRow.GetProperty("penalty").GetInt32());
        Assert.Equal(10, boundaryRow.GetProperty("net").GetInt32());
        Assert.Equal([TeamControlStatus.Counted, TeamControlStatus.IntervalExceeded],
            store.GetTeamRogaineResult(race, intervalTeam)!.Controls.Select(control => control.Status));
        AssertPdfMatches(limited);

        Assert.Equal(6, store.RollbackSimulatedReadouts(race));
        var rolledBack = await NextStandings(updates);
        Assert.False(rolledBack.GetProperty("simulated").GetBoolean());
        Assert.All(rolledBack.GetProperty("groups").EnumerateArray().SelectMany(group => group.GetProperty("rows").EnumerateArray()),
            row => Assert.Equal("Очікує на зчитки", row.GetProperty("status").GetString()));
        AssertPdfMatches(rolledBack);

        CardReadoutInput Simulate(int chip, int seconds, params (int Code, int Seconds)[] punches) =>
            new(chip, start.AddHours(3).AddSeconds(chip), null, start.AddSeconds(seconds),
                punches.Select(punch => new CardPunch(punch.Code, start.AddSeconds(punch.Seconds))).ToArray());

        void AssertPdfMatches(JsonElement standings)
        {
            var report = StageResultsReport.Load(store, race)!;
            var tables = ResultsPdf.CreateDocument(report).Sections[0].Elements.OfType<Table>().ToArray();
            var liveGroups = standings.GetProperty("groups");
            Assert.Equal(liveGroups.GetArrayLength(), tables.Length);
            string[] properties = ["place", "name", "members", "time", "collected", "penalty", "net", "status"];
            for (var groupIndex = 0; groupIndex < tables.Length; groupIndex++)
            {
                var table = tables[groupIndex];
                Assert.StartsWith(liveGroups[groupIndex].GetProperty("name").GetString()!, CellText(table.Rows[0].Cells[0]));
                Assert.Equal(["Місце", "Команда", "Склад", "Час", "Бали за КП", "Штраф", "Підсумок", "Статус"],
                    table.Rows[1].Cells.OfType<Cell>().Select(CellText));
                var liveRows = liveGroups[groupIndex].GetProperty("rows");
                Assert.Equal(liveRows.GetArrayLength() + 2, table.Rows.Count);
                for (var rowIndex = 0; rowIndex < liveRows.GetArrayLength(); rowIndex++)
                {
                    var row = liveRows[rowIndex];
                    var expected = properties.Select(property => property == "members"
                        ? string.Join(", ", row.GetProperty(property).EnumerateArray().Select(member => member.GetString()))
                        : row.GetProperty(property).ToString()).Select(value => string.IsNullOrEmpty(value) ? "-" : value);
                    Assert.Equal(expected, table.Rows[rowIndex + 2].Cells.OfType<Cell>().Select(CellText));
                }
            }
            using var pdf = PdfReader.Open(new MemoryStream(ResultsPdf.Create(report)), PdfDocumentOpenMode.Import);
            Assert.Equal(1, pdf.PageCount);
        }

        static string CellText(Cell cell) => string.Concat(cell.Elements.OfType<Paragraph>()
            .SelectMany(paragraph => paragraph.Elements.OfType<Text>()).Select(text => text.Content));
    }

    [AvaloniaFact]
    public async Task RogaineRulesMenuSavesValuesEnteredByTheOrganizer()
    {
        var store = new EventStore(DatabasePath);
        var competition = store.AddCompetition("Рогейн", RaceDate, isRogaine: true);
        var course = store.AddCourse(competition, "Дистанція", "31 42");
        store.UpdateControlPoint(competition, Assert.Single(store.GetControlPoints(competition), point => point.Code == 31), 15);
        store.AddClass(competition, "Відкрита", course);
        store.AddParticipants(competition, [new() { FamilyName = "Коваль", GivenName = "Ірина", ClassName = "Відкрита", Chip = "101" }]);
        var rules = Assert.Single(store.GetCompetitions()).Rogaine!;
        store.StartReadoutSimulation(competition, new SimulationSample(101, [31, 42]).CreateReadout(Start, 7, rules));
        var window = new MainWindow(store);
        window.Show();
        try
        {
            Assert.Equal("Правила рогейну…", window.FindControl<MenuItem>("ResultScoringMenu")!.Header);
            Assert.False(window.FindControl<MenuItem>("AddStageMenu")!.IsEnabled);
            window.FindControl<Button>("ReadoutsNav")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var journal = window.FindControl<DataGrid>("ReadoutsGrid")!;
            var details = window.FindControl<ReadoutDetails>("JournalReadoutDetails")!;
            Assert.Equal("Перевищення часу", Assert.IsType<ReadoutListRow>(journal.SelectedItem).DisqualificationLabel);
            Assert.Equal("Перевищення часу", details.FindControl<TextBlock>("OverallStatus")!.Text);
            Assert.Equal("1:10:01", details.FindControl<TextBlock>("ElapsedTime")!.Text);
            OpenScoringDialog(window, "Правила рогейну…");
            var dialog = Assert.Single(window.OwnedWindows.OfType<RogaineRulesDialog>());
            var limitInput = dialog.FindControl<TextBox>("Limit")!;
            Assert.Equal("1:00", limitInput.Text);
            limitInput.Text = "1:30";
            dialog.FindControl<TextBox>("Penalty")!.Text = "2";
            var maxOvertime = dialog.FindControl<TextBox>("MaxOvertime")!;
            Assert.Equal("10", maxOvertime.Text);
            maxOvertime.Text = "0";
            var save = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button => button.IsDefault);
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Equal(new RogaineRules(90, 2, MaxOvertimeMinutes: 0), Assert.Single(store.GetCompetitions()).Rogaine);
            Assert.Equal(15, store.GetRogainePoints(competition)[31]);
            Assert.Equal(1, store.GetRogainePoints(competition)[42]);
            Assert.Null(Assert.IsType<ReadoutListRow>(journal.SelectedItem).DisqualificationLabel);
            Assert.Equal("Дистанцію пройдено", details.FindControl<TextBlock>("OverallStatus")!.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CourseLimitCanBeSetCopiedAndClearedInTheCourseEditor(bool isRogaine)
    {
        var store = new EventStore(DatabasePath);
        var race = store.AddCompetition("Змагання", RaceDate, isRogaine);
        var courseId = store.AddCourse(race, "Коротка", "31 42");
        store.AddClass(race, "Відкрита", courseId);
        store.AddParticipants(race, [new() { FamilyName = "Коваль", GivenName = "Ірина", ClassName = "Відкрита", Chip = "101" }]);
        var window = new MainWindow(store);
        window.Show();
        try
        {
            Click(window, "CoursesNav");
            var courses = window.FindControl<DataGrid>("CoursesGrid")!;
            courses.SelectedIndex = 0;
            Click(window, "EditCourseButton");
            var edit = Assert.Single(window.OwnedWindows.OfType<CourseDialog>());
            var input = edit.FindControl<TextBox>("TimeLimitInput")!;
            Assert.Equal(isRogaine ? "Загальний · 1:00" : "Без ліміту", input.PlaceholderText);
            Assert.True(input.IsEffectivelyVisible);
            input.Text = "1:60";
            Click(edit, "SaveButton");
            Assert.True(edit.FindControl<TextBlock>("Error")!.IsVisible);
            input.Text = "0:45";
            Click(edit, "SaveButton");
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Equal("Ліміт часу · 0:45 год", window.FindControl<TextBlock>("SelectedCourseLimit")!.Text);
            Assert.Equal(45, Assert.Single(store.GetCourses(race)).TimeLimitMinutes);

            var rules = Assert.Single(store.GetCompetitions()).Rogaine;
            var late = new SimulationSample(101, [31, 42], TimeLimitMinutes: 45).CreateReadout(Start, 7, rules);
            store.StartReadoutSimulation(race, late);
            Click(window, "ReadoutsNav");
            var journal = window.FindControl<DataGrid>("ReadoutsGrid")!;
            var details = window.FindControl<ReadoutDetails>("JournalReadoutDetails")!;
            Assert.Equal("Перевищення часу", Assert.IsType<ReadoutListRow>(journal.SelectedItem).DisqualificationLabel);
            Assert.Equal("Перевищення часу", details.FindControl<TextBlock>("OverallStatus")!.Text);
            Assert.Contains("0:45 год", details.FindControl<TextBlock>("ReadoutIssues")!.Text);

            Click(window, "CoursesNav");
            Click(window, "CopyCourseButton");
            var copy = Assert.Single(window.OwnedWindows.OfType<CourseDialog>());
            var copiedLimit = copy.FindControl<TextBox>("TimeLimitInput")!;
            Assert.Equal("0:45", copiedLimit.Text);
            copiedLimit.Text = "";
            Click(copy, "SaveButton");
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var saved = new EventStore(DatabasePath).GetCourses(race);
            Assert.Equal(45, Assert.Single(saved, item => item.Id == courseId).TimeLimitMinutes);
            Assert.Null(Assert.Single(saved, item => item.Id != courseId).TimeLimitMinutes);
            var limitLabel = window.FindControl<TextBlock>("SelectedCourseLimit")!;
            Assert.Equal(isRogaine, limitLabel.IsVisible);
            if (isRogaine)
                Assert.Equal("Загальний ліміт часу · 1:00 год", limitLabel.Text);
        }
        finally
        {
            window.Close();
        }

        static void Click(Window window, string button) => window.FindControl<Button>(button)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    [Theory]
    [InlineData("2", 120)]
    [InlineData("0:01", 1)]
    [InlineData(" 1:17 ", 77)]
    [InlineData("25:05", 1505)]
    [InlineData("168:00", 10080)]
    [InlineData("168:01", null)]
    [InlineData("0:00", null)]
    [InlineData("1:60", null)]
    [InlineData("1:30:00", null)]
    public void CourseTimeLimitUsesHoursAndMinutesWithoutChangingPrecision(string input, int? expectedMinutes)
    {
        Assert.Equal(expectedMinutes.HasValue, CourseTimeLimit.TryParseHours(input, out var minutes));
        if (expectedMinutes is int expected)
        {
            Assert.Equal(expected, minutes);
            Assert.True(CourseTimeLimit.TryParseHours(CourseTimeLimit.FormatHours(expected), out var roundTrip));
            Assert.Equal(expected, roundTrip);
        }
    }

    [Fact]
    public void RogaineCourseTimeLimitSurvivesCopyAndReplaceFromImport()
    {
        var store = new EventStore(DatabasePath);
        var race = store.AddCompetition("Рогейн", RaceDate, isRogaine: true);
        var course = store.AddCourse(race, "Коротка", "31 42", new CourseTimeLimit(45));
        using (var connection = new SqliteConnection($"Data Source={DatabasePath}"))
        {
            connection.Open();
            connection.CreateCollation("UNICODE_NOCASE", StringComparer.OrdinalIgnoreCase.Compare);
            using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE courses RENAME COLUMN time_limit_minutes TO rogaine_limit_minutes";
            command.ExecuteNonQuery();
        }
        store = new EventStore(DatabasePath);
        Assert.Equal(45, Assert.Single(store.GetCourses(race)).TimeLimitMinutes);
        var copy = store.CopyCourse(race, course, "Копія", "31 42");
        store.UpdateCourse(race, course, "Основна", "31 42");
        var target = Assert.Single(store.GetCourseImportTargets(race), item => item.Course.Id == course);
        store.ImportCourses(race, [new CourseImportChange("Основна", [new CourseControl("51", 51)], target)]);

        var saved = store.GetCourses(race);
        Assert.All(saved, item => Assert.Equal(45, item.TimeLimitMinutes));
        Assert.Equal("51", Assert.Single(saved, item => item.Id == course).Controls);
        Assert.Equal("31 42", Assert.Single(saved, item => item.Id == copy).Controls);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 3)]
    [InlineData(60000, 3)]
    [InlineData(60001, 6)]
    public void RogaineChargesForEachStartedMinuteOverTheLimit(int delayMilliseconds, int expectedPenalty)
    {
        var comparison = CourseCheck.CompareUnordered(new Course(1, "КП", "31 42"),
            [new CardPunch(42, null), new CardPunch(42, null)]);
        var rules = new RogaineRules(60, 3);
        var score = rules.Score(TimeSpan.FromHours(1) + TimeSpan.FromMilliseconds(delayMilliseconds), comparison, null);
        Assert.Equal(1, score.Collected);
        Assert.Equal(expectedPenalty, score.Penalty);
        Assert.Equal(expectedPenalty == 0 ? 1 : 0, score.Net);
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(0, 1, true)]
    [InlineData(10, 600000, false)]
    [InlineData(10, 600001, true)]
    [InlineData(null, 600001, false)]
    public void RogaineChecksDisqualificationBeforeRoundingTheTime(int? maximum, int lateMilliseconds, bool disqualified)
    {
        var rules = new RogaineRules(MaxOvertimeMinutes: maximum);
        var finish = Start.AddHours(1).AddMilliseconds(lateMilliseconds);
        var course = new Course(1, "КП", "31 42");
        Assert.Equal(disqualified ? ReadoutStatus.Disqualified : ReadoutStatus.Ok,
            ReadoutAssessment.Evaluate(true, course, Start, finish, [], rules).Status);
        Assert.Equal(ReadoutStatus.Incomplete, ReadoutAssessment.Evaluate(true, course, null, finish, [], rules).Status);
    }

    [Fact]
    public void RogaineMigratesExistingRulesWithoutApplyingAnOvertimeCapRetroactively()
    {
        var store = new EventStore(DatabasePath);
        var race = store.AddCompetition("Рогейн", RaceDate, isRogaine: true);
        store.SetRogaineRules(race, new RogaineRules(90, 3));
        using (var connection = new SqliteConnection($"Data Source={DatabasePath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE rogaine_rules DROP COLUMN max_overtime_minutes";
            command.ExecuteNonQuery();
        }

        store = new EventStore(DatabasePath);
        Assert.Equal(new RogaineRules(90, 3, MaxOvertimeMinutes: null), Assert.Single(store.GetCompetitions()).Rogaine);
        var second = store.AddCompetition("Новий рогейн", RaceDate, isRogaine: true);
        Assert.Equal(10, store.GetCompetitions().Single(item => item.Id == second).Rogaine!.MaxOvertimeMinutes);
    }

    [Fact]
    public async Task OpenWebReportClearsAnUnavailableCompetitionAndReceivesStandingsAfterRestore()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateCompetition(store);
        store.AddReadout(competition, Readout(101, minutes: 25));
        await using var server = await LiveResultsServer.StartAsync(store);
        using var client = new HttpClient { BaseAddress = server.GetAddress(competition) };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var response = await client.GetAsync("events", HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        await using var updates = SseParser.Create(stream).EnumerateAsync(token).GetAsyncEnumerator(token);
        Assert.Single((await NextStandings(updates)).GetProperty("groups").EnumerateArray());

        store.SetCompetitionTrashed(competition, trashed: true);
        Assert.True(await updates.MoveNextAsync());
        Assert.Equal("competition-unavailable", updates.Current.EventType);
        using var missingPage = await client.GetAsync("", token);
        using var missingStandings = await client.GetAsync("standings", token);
        Assert.Equal(HttpStatusCode.NotFound, missingPage.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missingStandings.StatusCode);

        store.SetCompetitionTrashed(competition, trashed: false);
        Assert.Single((await NextStandings(updates)).GetProperty("groups").EnumerateArray());
        response.Dispose();
    }

    [Fact]
    public async Task OpenWebReportUpdatesBothResultsAfterAChipSwap()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateCompetition(store);
        store.AddReadout(competition, Readout(101, minutes: 25));
        var secondId = store.AddReadout(competition, Readout(102, minutes: 20));
        var first = Assert.Single(store.GetReadouts(competition), readout => readout.Chip == 101);
        var other = Assert.Single(store.GetParticipants(competition), participant => participant.Chip == "102");
        await using var server = await LiveResultsServer.StartAsync(store);
        using var client = new HttpClient { BaseAddress = server.GetAddress(competition) };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var response = await client.GetAsync("events", HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        await using var updates = SseParser.Create(stream).EnumerateAsync(token).GetAsyncEnumerator(token);
        var before = (await NextStandings(updates)).GetProperty("groups")[0].GetProperty("rows");
        Assert.Equal("Савчук Олена", before[0].GetProperty("name").GetString());

        store.SwapReadoutChips(competition, first, other, [secondId], secondId);
        var after = (await NextStandings(updates)).GetProperty("groups")[0].GetProperty("rows");
        Assert.Equal("Коваль Ірина", after[0].GetProperty("name").GetString());
        Assert.Equal("20:00", after[0].GetProperty("time").GetString());
        Assert.Equal("Савчук Олена", after[1].GetProperty("name").GetString());
        Assert.Equal("25:00", after[1].GetProperty("time").GetString());
    }

    private static long CreateCompetition(EventStore store)
    {
        var id = store.AddCompetition("Весняний старт", RaceDate);
        store.AddCourse(id, "Середня", "31 42");
        var course = Assert.Single(store.GetCourses(id));
        store.AddClass(id, "Ж21", course.Id);
        store.AddClass(id, "Ж35", course.Id);
        store.AddParticipants(id,
        [
            new() { FamilyName = "Коваль", GivenName = "Ірина", ClassName = "Ж21", Club = "Компас", Chip = "101" },
            new() { FamilyName = "Савчук", GivenName = "Олена", ClassName = "Ж21", Club = "Січ", Chip = "102" },
            new() { FamilyName = "Лисенко", GivenName = "Ольга", ClassName = "Ж21", Chip = "103" },
            new() { FamilyName = "Петренко", GivenName = "Ганна", ClassName = "Ж35", Chip = "104" },
            new() { FamilyName = "Нечай", GivenName = "Катерина", ClassName = "Ж21", Chip = "105" },
            new() { FamilyName = "Ткач", GivenName = "Єва", ClassName = "Ж21", Chip = "106" }
        ]);
        return id;
    }

    private static CardReadoutInput Readout(int chip, int minutes, bool missingControl = false) =>
        new(chip, Start.AddMinutes(minutes + 1), Start, Start.AddMinutes(minutes),
            missingControl ? [new(31, null)] : [new(31, null), new(42, null)]);

    public void Dispose() => _directory.Delete(recursive: true);
}
