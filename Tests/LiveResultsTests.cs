using System.Net;
using System.Net.ServerSentEvents;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;
using PunchDesk.LiveResults;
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

    private static void OpenScoringDialog(MainWindow window)
    {
        if (NativeMenu.GetMenu(window) is not { } menu)
        {
            window.FindControl<MenuItem>("ResultScoringMenu")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            return;
        }

        var results = Assert.Single(menu.Items.OfType<NativeMenuItem>(), item => item.Header == "Результати");
        var scoring = Assert.Single(results.Menu!.Items.OfType<NativeMenuItem>(), item => item.Header == "Нарахування балів…");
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
