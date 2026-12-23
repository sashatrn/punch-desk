using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using PdfSharp.Pdf.IO;
using PunchDesk.Data;
using PunchDesk.LiveResults;
using PunchDesk.Reports;
using PunchDesk.Views;
using Xunit;

namespace PunchDesk.Tests;

public sealed class CompetitionStageTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("punchdesk-stages-");
    private string DatabasePath => Path.Combine(_directory.FullName, "test.db");
    private static readonly DateOnly RaceDate = new(2027, 4, 17);
    private static readonly DateTimeOffset Start = new(2027, 4, 17, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void OpeningALegacyDatabaseAssignsDaysWithoutChangingProtocolsOrReadoutHistory()
    {
        var store = new EventStore(DatabasePath);
        var active = SetUpCompetition(store, isTest: false);
        var trashed = SetUpCompetition(store, isTest: true);
        store.SetCompetitionTrashed(trashed.Id, trashed: true);
        var initialProtocol = store.GetStartProtocol(active.Id);
        var initialResults = SerializeResults(store, active.Id);
        var initialStartList = IofStartList.Create(active, initialProtocol);
        var initialReadouts = store.GetReadouts(active.Id, includeDeleted: true);

        using (var connection = OpenDatabase())
        using (var legacy = connection.CreateCommand())
        {
            // Reconstruct the single-day tables of the original schema from the populated fixture.
            legacy.CommandText = """
                PRAGMA foreign_keys = OFF;
                DROP VIEW course_sequences;
                CREATE TABLE old_courses (id INTEGER PRIMARY KEY, competition_id INTEGER NOT NULL REFERENCES competitions(id),
                    name TEXT NOT NULL COLLATE UNICODE_NOCASE, length_meters REAL CHECK(length_meters >= 0),
                    UNIQUE(competition_id, name), UNIQUE(competition_id, id));
                INSERT INTO old_courses SELECT id, competition_id, name, length_meters FROM courses;
                CREATE TABLE old_classes (id INTEGER PRIMARY KEY, competition_id INTEGER NOT NULL REFERENCES competitions(id),
                    name TEXT NOT NULL COLLATE UNICODE_NOCASE, course_id INTEGER NOT NULL, team_category INTEGER NOT NULL DEFAULT 0,
                    FOREIGN KEY(competition_id, course_id) REFERENCES courses(competition_id, id),
                    UNIQUE(competition_id, name), UNIQUE(competition_id, id));
                INSERT INTO old_classes SELECT g.id, g.competition_id, g.name, sc.course_id, g.team_category
                    FROM race_classes g JOIN stage_group_courses sc ON sc.class_id = g.id;
                DROP TABLE stage_group_courses;
                DROP TABLE race_classes;
                ALTER TABLE old_classes RENAME TO race_classes;
                DROP TABLE courses;
                ALTER TABLE old_courses RENAME TO courses;
                DROP INDEX card_readouts_by_stage;
                ALTER TABLE card_readouts DROP COLUMN stage_id;
                CREATE TABLE old_starts AS SELECT participant_id, start_second FROM participant_starts;
                DROP TABLE participant_starts;
                ALTER TABLE old_starts RENAME TO participant_starts;
                CREATE TABLE old_preferences AS SELECT competition_id, parallel_limit, separate_shared_first_control FROM start_protocol_preferences;
                DROP TABLE start_protocol_preferences;
                ALTER TABLE old_preferences RENAME TO start_protocol_preferences;
                CREATE TABLE old_priorities AS SELECT competition_id, class_id, position FROM start_group_priorities;
                DROP TABLE start_group_priorities;
                ALTER TABLE old_priorities RENAME TO start_group_priorities;
                CREATE TABLE old_intervals AS SELECT competition_id, class_id, minimum_seconds FROM start_group_minimum_intervals;
                DROP TABLE start_group_minimum_intervals;
                ALTER TABLE old_intervals RENAME TO start_group_minimum_intervals;
                DROP TABLE stage_participant_exclusions;
                DROP TABLE competition_stages;
                PRAGMA foreign_keys = ON;
                """;
            legacy.ExecuteNonQuery();
        }

        store = new EventStore(DatabasePath);
        var stage = AssertSingleStage(store, active);
        var trashedStage = AssertSingleStage(store, trashed);
        Assert.NotEqual(stage.Id, trashedStage.Id);
        AssertStageData(stage, expectedCourses: 1);
        AssertStageData(trashedStage, expectedCourses: 3);
        Assert.Equal(initialProtocol.Entries, store.GetStartProtocol(active.Id).Entries);
        Assert.Equal(initialProtocol.GroupPriority, store.GetStartProtocol(active.Id).GroupPriority);
        Assert.Equal(initialResults, SerializeResults(store, active.Id));
        Assert.Equal(initialReadouts, store.GetReadouts(active.Id, includeDeleted: true));
        Assert.Equal(initialStartList, IofStartList.Create(active, store.GetStartProtocol(active.Id)));
        Assert.Equal(trashed.Id, Assert.Single(store.GetTrashedCompetitions()).Id);

        store = new EventStore(DatabasePath);
        Assert.Equal(stage, AssertSingleStage(store, active));
        store.PermanentlyDeleteCompetition(trashed.Id);
        Assert.Empty(store.GetStages(trashed.Id));
        AssertStageData(stage, expectedCourses: 1);
    }

    [Fact]
    public void ANewSingleDayStoresAllRaceDataOnItsAutomaticStageAndExportsNormally()
    {
        var store = new EventStore(DatabasePath);
        var race = SetUpCompetition(store, isTest: false);
        var stage = AssertSingleStage(store, race);
        AssertStageData(stage, expectedCourses: 1);

        var protocol = store.GetStartProtocol(race.Id);
        Assert.Equal(new TimeOnly(10, 2, 30), Assert.Single(protocol.Entries).Time);
        var result = Assert.Single(Assert.Single(store.GetResults(race.Id)!.Groups).Rows);
        Assert.Equal(ReadoutStatus.Ok, result.Status);
        Assert.Equal(TimeSpan.FromMinutes(20), result.Elapsed);
        using var startPdf = PdfReader.Open(new MemoryStream(StartProtocolPdf.Create(race, protocol, StartProtocolFormat.Group)),
            PdfDocumentOpenMode.Import);
        using var resultsPdf = PdfReader.Open(new MemoryStream(ResultsPdf.Create(IndividualResultsReport.From(store.GetResults(race.Id)!))),
            PdfDocumentOpenMode.Import);
        Assert.Equal(1, startPdf.PageCount);
        Assert.Equal(1, resultsPdf.PageCount);
    }

    [Fact]
    public async Task SameChipProducesIndependentStartsReadoutsAndReportsForEachDay()
    {
        var store = new EventStore(DatabasePath);
        var race = SetUpCompetition(store, isTest: false);
        var first = AssertSingleStage(store, race);
        var second = store.AddStage(race.Id, "День 2", RaceDate.AddDays(1));
        var secondStore = store.ForStage(second);
        var firstStore = store.ForStage(first);
        var group = Assert.Single(secondStore.GetClasses(race.Id));
        Assert.Equal(0, group.CourseId);
        Assert.Empty(secondStore.GetStartProtocol(race.Id).Entries);
        Assert.Empty(secondStore.GetReadouts(race.Id));

        secondStore.AddCourse(race.Id, "Довга", "62 63");
        var course = Assert.Single(secondStore.GetCourses(race.Id));
        secondStore.UpdateClass(race.Id, group.Id, group.Name, course.Id);
        var secondProtocol = secondStore.GetStartProtocol(race.Id);
        var entry = Assert.Single(secondProtocol.Entries);
        Assert.Equal(810001, entry.Chip);
        Assert.Null(entry.Time);
        secondStore.SaveStartProtocol(secondProtocol, [group.Id], [new(entry.ParticipantId, new TimeOnly(11, 4))], 3);
        var secondStart = Start.AddDays(1).AddHours(1);
        var readoutId = secondStore.AddReadout(race.Id,
            new CardReadoutInput(810001, secondStart.AddMinutes(35), secondStart, secondStart.AddMinutes(34), [new(62, null), new(63, null)]));
        CheckDay(firstStore, first, "31 42", "10:02:30", 20);
        CheckDay(secondStore, second, "62 63", "11:04:00", 34);

        secondStore.SetStageParticipation(race.Id, entry.ParticipantId, included: false);
        Assert.Empty(secondStore.GetStartProtocol(race.Id).Entries);
        Assert.Empty(secondStore.GetResults(race.Id)!.Groups);
        Assert.Single(secondStore.GetReadouts(race.Id));
        Assert.Single(firstStore.GetStartProtocol(race.Id).Entries);
        secondStore.SetStageParticipation(race.Id, entry.ParticipantId, included: true);
        Assert.Equal(new TimeOnly(11, 4), Assert.Single(secondStore.GetStartProtocol(race.Id).Entries).Time);
        secondStore.AddClass(race.Id, "Інша група", course.Id);
        var destination = Assert.Single(secondStore.GetClasses(race.Id), item => item.Id != group.Id);
        Assert.Throws<RegistrationException>(() =>
            secondStore.DeleteClass(race.Id, secondStore.GetClassRemoval(race.Id, group.Id), destination));
        Assert.Equal(group.Id, Assert.Single(firstStore.GetStartProtocol(race.Id).Entries).GroupId);
        Assert.Empty(firstStore.GetReadoutPunches(race.Id, readoutId));
        Assert.Equal(entry.ParticipantId, Assert.Single(secondStore.GetReadouts(race.Id)).ParticipantId);

        await using var server = await LiveResultsServer.StartAsync(store);
        using var client = new HttpClient();
        var cancellation = TestContext.Current.CancellationToken;
        var address = server.GetAddress(race.Id, second.Id);
        var json = await client.GetFromJsonAsync<JsonElement>(new Uri(address, "standings"), cancellation);
        Assert.Equal("Весняний старт · День 2", json.GetProperty("title").GetString());
        Assert.Equal("34:00", json.GetProperty("groups")[0].GetProperty("rows")[0].GetProperty("time").GetString());
        var firstJson = await client.GetFromJsonAsync<JsonElement>(new Uri(server.GetAddress(race.Id, first.Id), "standings"), cancellation);
        Assert.Equal("20:00", firstJson.GetProperty("groups")[0].GetProperty("rows")[0].GetProperty("time").GetString());
        using var missing = await client.GetAsync(new Uri(server.GetAddress(race.Id, second.Id + 100), "standings"), cancellation);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        secondStore.MoveReadoutToStage(race.Id, readoutId, first.Id);
        Assert.Empty(secondStore.GetReadouts(race.Id));
        Assert.Equal(ReadoutStatus.CourseError, Assert.Single(Assert.Single(firstStore.GetResults(race.Id)!.Groups).Rows).Status);
        firstStore.MoveReadoutToStage(race.Id, readoutId, second.Id);
        CheckDay(firstStore, first, "31 42", "10:02:30", 20);
        CheckDay(secondStore, second, "62 63", "11:04:00", 34);

        void CheckDay(EventStore dayStore, CompetitionStage stage, string controls, string time, int elapsed)
        {
            Assert.Equal(controls, Assert.Single(dayStore.GetCourses(race.Id)).Controls);
            var xml = System.Text.Encoding.UTF8.GetString(IofStartList.Create(stage.ReportCompetition(race), dayStore.GetStartProtocol(race.Id)));
            Assert.Contains($"{stage.Date:yyyy-MM-dd}T{time}", xml);
            var result = Assert.Single(Assert.Single(dayStore.GetResults(race.Id)!.Groups).Rows);
            Assert.Equal(ReadoutStatus.Ok, result.Status);
            Assert.Equal(TimeSpan.FromMinutes(elapsed), result.Elapsed);
            using var startPdf = PdfReader.Open(new MemoryStream(StartProtocolPdf.Create(stage.ReportCompetition(race),
                dayStore.GetStartProtocol(race.Id), StartProtocolFormat.Group)), PdfDocumentOpenMode.Import);
            using var resultPdf = PdfReader.Open(new MemoryStream(ResultsPdf.Create(IndividualResultsReport.From(dayStore.GetResults(race.Id)!))),
                PdfDocumentOpenMode.Import);
            Assert.Contains(stage.Name, startPdf.Info.Title);
            Assert.Contains(stage.Name, resultPdf.Info.Title);
        }
    }

    [AvaloniaFact]
    public async Task AddingASecondDayShowsThePickerAndSwitchesTheJournal()
    {
        var store = new EventStore(DatabasePath);
        var race = SetUpCompetition(store, isTest: false);
        var first = AssertSingleStage(store, race);
        var window = new MainWindow(store);
        window.Show();
        try
        {
            var picker = window.FindControl<ComboBox>("StagePicker")!;
            Assert.False(picker.IsVisible);
            if (NativeMenu.GetMenu(window) is { } menu)
            {
                var competition = Assert.Single(menu.Items.OfType<NativeMenuItem>(), item => item.Header == "Змагання");
                var add = Assert.Single(competition.Menu!.Items.OfType<NativeMenuItem>(), item => item.Header == "Додати етап…");
                ((INativeMenuItemExporterEventsImplBridge)add).RaiseClicked();
            }
            else
                window.FindControl<MenuItem>("AddStageMenu")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

            var dialog = Assert.Single(window.OwnedWindows.OfType<CompetitionDialog>());
            var save = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button => Equals(button.Content, "Створити"));
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.True(picker.IsVisible);
            Assert.Equal(2, Assert.IsType<CompetitionStage>(picker.SelectedItem).Number);

            window.FindControl<Button>("ReadoutsNav")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var journal = window.FindControl<DataGrid>("ReadoutsGrid")!;
            Assert.Empty(journal.ItemsSource!.Cast<object>());
            picker.SelectedItem = Assert.Single(store.GetStages(race.Id), stage => stage.Id == first.Id);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Single(journal.ItemsSource!.Cast<object>());
        }
        finally
        {
            window.Close();
        }
    }

    private static Competition SetUpCompetition(EventStore store, bool isTest)
    {
        var race = isTest ? store.AddTestCompetition("Тестовий старт", RaceDate.AddDays(1))
            : store.AddCompetition("Весняний старт", RaceDate);
        if (!isTest)
        {
            store.AddCourse(race, "Довга", "31 42");
            store.AddClass(race, "Еліта", Assert.Single(store.GetCourses(race)).Id);
            store.AddParticipants(race, [new ParticipantRow
                { FamilyName = "Коваль", GivenName = "Ірина", ClassName = "Еліта", Club = "Ліс", Chip = "810001" }]);
        }

        var protocol = store.GetStartProtocol(race);
        var groupId = protocol.Entries[0].GroupId;
        var times = protocol.Entries.Where(item => item.GroupId == groupId)
            .Select((item, index) => new StartAssignment(item.ParticipantId, new TimeOnly(10, 1).AddMinutes(index))).ToArray();
        store.SaveStartProtocol(protocol, [groupId], times, 2, minimumGroupIntervalSeconds: 60, groupPriority: [groupId]);
        if (!isTest)
            store.SetParticipantStart(race, Assert.Single(store.GetStartProtocol(race).Entries), new TimeOnly(10, 2, 30));

        var input = new CardReadoutInput(810001, Start.AddMinutes(21), Start, Start.AddMinutes(20),
            [new(31, Start.AddMinutes(5)), new(42, Start.AddMinutes(10))]);
        store.AddReadout(race, input);
        var deleted = store.AddReadout(race, input with { ReceivedAt = Start.AddMinutes(25) });
        store.SetReadoutDeleted(race, deleted, deleted: true);
        return Assert.Single(store.GetCompetitions(), item => item.Id == race);
    }

    private static CompetitionStage AssertSingleStage(EventStore store, Competition race)
    {
        var stage = Assert.Single(store.GetStages(race.Id));
        Assert.Equal(1, stage.Number);
        Assert.Equal(race.Date, stage.Date);
        Assert.Equal(race.Id, stage.CompetitionId);
        return stage;
    }

    private void AssertStageData(CompetitionStage stage, int expectedCourses)
    {
        using var connection = OpenDatabase();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT (SELECT COUNT(*) FROM courses WHERE competition_id = $event AND stage_id = $stage),
                   (SELECT COUNT(*) FROM card_readouts WHERE competition_id = $event AND stage_id = $stage),
                   (SELECT COUNT(*) FROM participant_starts s JOIN participants p ON p.id = s.participant_id
                    WHERE p.competition_id = $event AND s.stage_id = $stage),
                   (SELECT COUNT(*) FROM start_protocol_preferences WHERE competition_id = $event AND stage_id = $stage),
                   (SELECT COUNT(*) FROM start_group_priorities WHERE competition_id = $event AND stage_id = $stage),
                   (SELECT COUNT(*) FROM start_group_minimum_intervals WHERE competition_id = $event AND stage_id = $stage)
            """;
        command.Parameters.AddWithValue("$event", stage.CompetitionId);
        command.Parameters.AddWithValue("$stage", stage.Id);
        using var row = command.ExecuteReader();
        Assert.True(row.Read());
        Assert.Equal(expectedCourses, row.GetInt32(0));
        Assert.Equal(2, row.GetInt32(1));
        Assert.True(row.GetInt32(2) > 0);
        Assert.Equal(1, row.GetInt32(3));
        Assert.Equal(1, row.GetInt32(4));
        Assert.Equal(1, row.GetInt32(5));
    }

    private SqliteConnection OpenDatabase()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabasePath, ForeignKeys = true }.ToString());
        connection.Open();
        connection.CreateCollation("UNICODE_NOCASE", StringComparer.OrdinalIgnoreCase.Compare);
        return connection;
    }

    private static string SerializeResults(EventStore store, long eventId) =>
        JsonSerializer.Serialize(IndividualResultsReport.From(store.GetResults(eventId)!));

    public void Dispose() => _directory.Delete(recursive: true);
}
