using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;
using PunchDesk.Views;
using Xunit;

namespace PunchDesk.Tests;

public sealed class TeamRogaineTests : IDisposable
{
    private static readonly DateOnly RaceDate = new(2027, 4, 17);
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("punchdesk-team-rogaine-");
    private string DatabasePath => Path.Combine(_directory.FullName, "test.db");
    private EventStore OpenStore() => new(DatabasePath);

    [Fact]
    public void TeamFormatKeepsItsStartGroupAndTeamSizesAcrossReopen()
    {
        var store = OpenStore();
        var individual = store.AddCompetition("Індивідуальний", RaceDate, isRogaine: true);
        var race = store.AddCompetition("Командний", RaceDate, CompetitionFormat.TeamRogaine);
        var course = store.AddCourse(race, "Спільні КП", "31 42");
        var group = store.AddClass(race, "Відкрита", course);
        var ids = AddRoster(store, race, "Відкрита", 20);
        var start = new TimeOnly(10, 15, 23);

        Assert.False(store.GetCompetitions().Single(item => item.Id == individual).IsTeamRogaine);
        Assert.Null(store.GetTeamRogaineStart(race));
        Assert.Throws<RegistrationException>(() => store.SetTeamRogaineStart(individual, start));
        Assert.Throws<RegistrationException>(() => store.AddStage(race, "Другий етап", RaceDate.AddDays(1)));
        Assert.Throws<RegistrationException>(() => store.SaveRogaineTeam(race, null, 1, "Порожня", group, []));

        store.SetTeamRogaineStart(race, start);
        store.SaveRogaineTeam(race, null, 7, "Один", group, [ids[0]]);
        store.SaveRogaineTeam(race, null, 8, "Велика", group, ids[1..]);
        store.RememberCompetition(race);

        store = OpenStore();
        var reopened = Assert.Single(store.GetRecentCompetitions());
        Assert.True(reopened.IsTeamRogaine);
        Assert.NotNull(reopened.Rogaine);
        Assert.Equal(start, store.GetTeamRogaineStart(race));
        var teams = store.GetRogaineTeams(race);
        Assert.Equal([7, 8], teams.Select(item => item.Number));
        Assert.Equal([1, 19], teams.Select(item => item.MemberCount));
        Assert.All(teams, item => Assert.Equal((group, "Відкрита", "Спільні КП"), (item.ClassId, item.ClassName, item.CourseName)));
        Assert.Null(store.GetResults(race));
    }

    [Fact]
    public void MembershipUpdatesAreAtomicAndRemovalProtectsDependencies()
    {
        var store = OpenStore();
        var race = store.AddCompetition("Командний", RaceDate, CompetitionFormat.TeamRogaine);
        var group = store.AddClass(race, "Група", store.AddCourse(race, "Дистанція", "31"));
        var ids = AddRoster(store, race, "Група", 4);
        var first = store.SaveRogaineTeam(race, null, 1, "Компас", group, [ids[0]]);
        var second = store.SaveRogaineTeam(race, null, 2, "Обрій", group, [ids[1], ids[2]]);
        var oldRoster = Assert.Single(store.GetRogaineTeams(race), item => item.Id == first).Members;

        Assert.Throws<RegistrationException>(() => store.SaveRogaineTeam(race, first, 3, "Інша", group, [ids[3], ids[1]]));
        Assert.Throws<RegistrationException>(() => store.SaveRogaineTeam(race, first, 2, "Інша", group, [ids[3]]));
        Assert.Throws<RegistrationException>(() => store.SaveRogaineTeam(race, first, 3, "Інша", group, [ids[3], ids[3]]));
        Assert.Throws<RegistrationException>(() => store.SaveRogaineTeam(race, first, 3, "Інша", group, [long.MaxValue]));
        var unchanged = Assert.Single(store.GetRogaineTeams(race), item => item.Id == first);
        Assert.Equal(1, unchanged.Number);
        Assert.Equal("Компас", unchanged.Name);
        Assert.Equal(oldRoster, unchanged.Members);
        Assert.Throws<RegistrationException>(() => store.GetParticipantRemoval(race, ids[0]));
        Assert.Throws<RegistrationException>(() => store.GetClassRemoval(race, group));

        store.DeleteRogaineTeam(race, second);
        store.SaveRogaineTeam(race, first, 1, "Компас", group, [ids[1]]);
        Assert.Equal(ids[1], Assert.Single(Assert.Single(store.GetRogaineTeams(race)).Members).ParticipantId);
        store.RemoveParticipant(race, store.GetParticipantRemoval(race, ids[0]));
        store.SetCompetitionTrashed(race, true);
        Assert.True(Assert.Single(store.GetTrashedCompetitions()).IsTeamRogaine);
        store.PermanentlyDeleteCompetition(race);
        Assert.Empty(store.GetTrashedCompetitions());
        Assert.Empty(store.GetRogaineTeams(race));
    }

    [Fact]
    public void SimulationCountsSharedControlsAndUsesFinishTimesAcrossTheOvertimeBoundary()
    {
        var store = OpenStore();
        var race = store.AddCompetition("Командний", RaceDate, CompetitionFormat.TeamRogaine);
        var course = store.AddCourse(race, "Дистанція", "41 57 121", new CourseTimeLimit(45));
        var group = store.AddClass(race, "Відкрита", course);
        var ids = AddRoster(store, race, "Відкрита", 8);
        var teams = Enumerable.Range(0, 4).Select(index => store.SaveRogaineTeam(race, null, index + 1,
            $"Команда {index + 1}", group, ids[(index * 2)..(index * 2 + 2)])).ToArray();
        var start = new TimeOnly(10, 0);
        store.SetTeamRogaineStart(race, start);
        var sharedStart = TeamRogaineResults.ResolveStart(RaceDate, start)!.Value;
        var rules = new RogaineRules(60, 2, MaxOvertimeMinutes: 10);
        store.SetRogaineRules(race, rules);
        var points = new Dictionary<int, int> { [41] = 4, [57] = 5, [121] = 12 };
        foreach (var point in store.GetControlPoints(race))
            store.UpdateControlPoint(race, point, points[point.Code!.Value]);

        var samples = ReadoutSimulation.CreateTeamSamples(store.GetRogaineTeams(race), store.GetClasses(race), store.GetCourses(race),
            store.GetParticipants(race), sharedStart);
        CardReadoutInput Simulate(SimulationSample sample, int sequence) => sample.CreateReadout(sharedStart.AddHours(3).AddSeconds(sequence), sequence, rules);
        Assert.Equal(TeamRogaineStatus.WaitingForReadouts, Result(0).Status);
        var first = Simulate(samples.Dequeue(), 0);
        var (run, _) = store.StartReadoutSimulation(race, first);
        var waiting = Result(0);
        Assert.Equal(1, waiting.ReadoutCount);
        Assert.Null(waiting.Finish);
        Assert.Null(waiting.Score);
        Assert.All(waiting.Controls, control => Assert.False(control.Counted));

        var second = Simulate(samples.Dequeue(), 1);
        store.AddSimulatedReadout(race, run, second);
        var completed = Result(0);
        Assert.Equal(TeamRogaineStatus.Ok, completed.Status);
        Assert.Equal(second.Finish, completed.Finish);
        Assert.Equal(TimeSpan.FromMinutes(44.5), completed.Elapsed);
        Assert.Equal([57, 121], completed.Controls.Where(control => control.Counted).Select(control => control.Code));
        Assert.Equal(17, completed.Score!.Net);

        var sequence = 2;
        while (samples.TryDequeue(out var sample))
        {
            var input = Simulate(sample, sequence++);
            store.AddSimulatedReadout(race, run, input);
        }
        var boundary = Result(1);
        Assert.Equal(TeamRogaineStatus.Ok, boundary.Status);
        Assert.Equal(sharedStart.AddMinutes(55), boundary.Finish);
        Assert.Equal(20, boundary.Score!.Penalty);
        Assert.Equal(1, boundary.Score.Net);
        Assert.Equal(sharedStart.AddMinutes(55).AddSeconds(1), Result(2).Finish);
        Assert.Equal(TeamRogaineStatus.OverTime, Result(2).Status);
        Assert.Null(Result(2).Score);
        Assert.Equal(TeamRogaineStatus.MissingFinish, Result(3).Status);
        Assert.Null(Result(3).Score);

        // The card arrives last, even though its recorded finish is earlier than the other member's.
        var corrected = first with
        {
            ReceivedAt = sharedStart.AddHours(4),
            Start = null,
            Punches = [new(41, null), new(41, null), new(121, null), new(57, sharedStart.AddSeconds(-1)), new(99, null)]
        };
        var correctionId = store.AddSimulatedReadout(race, run, corrected);
        Assert.Equal(second.Finish, Result(0).Finish);
        Assert.Equal([41, 121], Result(0).Controls.Where(control => control.Counted).Select(control => control.Code));
        Assert.Equal(16, Result(0).Score!.Net);
        Assert.Equal(correctionId, Result(0).Members[0].Readout!.Id);
        store.SetReadoutDeleted(race, correctionId, deleted: true);
        Assert.Equal(17, Result(0).Score!.Net);
        store.SetReadoutDeleted(race, correctionId, deleted: false);
        Assert.Equal(16, Result(0).Score!.Net);

        store.SetTeamRogaineStart(race, null);
        Assert.Equal(TeamRogaineStatus.MissingStart, Result(0).Status);
        Assert.Null(Result(0).Score);
        Assert.Equal(9, store.RollbackSimulatedReadouts(race));
        Assert.Equal(0, Result(0).ReadoutCount);

        TeamRogaineResult Result(int index) => store.GetTeamRogaineResult(race, teams[index])!;
    }

    [AvaloniaFact]
    public async Task ControlIntervalUsesTheFirstAndLastPunchIncludingRepeatsAndShowsWhyInTheJournal()
    {
        var store = OpenStore();
        var race = store.AddCompetition("Командний", RaceDate, CompetitionFormat.TeamRogaine);
        var group = store.AddClass(race, "Група", store.AddCourse(race, "Дистанція", "41 57 121 201"));
        var id = store.SaveRogaineTeam(race, null, 1, "Обрій", group, AddRoster(store, race, "Група", 2));
        var time = new TimeOnly(9, 0);
        store.SetTeamRogaineStart(race, time);
        var start = TeamRogaineResults.ResolveStart(RaceDate, time)!.Value;
        var finish = start.AddMinutes(45);
        var (run, _) = store.StartReadoutSimulation(race, new CardReadoutInput(1001, finish.AddMinutes(1), null, finish,
        [
            new(41, start.AddMinutes(11)), new(41, start.AddMinutes(10)), new(41, finish.AddSeconds(1)),
            new(57, start.AddMinutes(20)), new(121, start.AddMinutes(30)), new(121, null), new(201, start.AddMinutes(35))
        ]));
        store.AddSimulatedReadout(race, run, new CardReadoutInput(1002, finish.AddMinutes(2), null, finish,
        [
            new(41, start.AddMinutes(10).AddSeconds(30)), new(57, start.AddMinutes(20).AddSeconds(30)),
            new(57, start.AddMinutes(21).AddSeconds(1)), new(121, start.AddMinutes(30))
        ]));
        Assert.Equal(21, store.GetTeamRogaineResult(race, id)!.Score!.Net);

        var window = new MainWindow(store);
        window.Show();
        try
        {
            window.FindControl<Button>("ReadoutsNav")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var details = window.FindControl<TeamRogaineDetails>("JournalTeamDetails")!;
            var matrix = details.FindControl<DataGrid>("TeamControlMatrix")!;
            var edit = OpenRules();
            var input = edit.FindControl<TextBox>("TeamControlInterval")!;
            Assert.True(input.IsEffectivelyVisible);
            Assert.True(string.IsNullOrWhiteSpace(input.Text));
            input.Text = "1";
            await Save(edit);

            var reopened = OpenStore();
            Assert.Equal(1, Assert.Single(reopened.GetCompetitions()).Rogaine!.MaxTeamControlIntervalMinutes);
            var result = reopened.GetTeamRogaineResult(race, id)!;
            Assert.Equal([TeamControlStatus.Counted, TeamControlStatus.IntervalExceeded, TeamControlStatus.MissingTime, TeamControlStatus.Missing],
                result.Controls.Select(control => control.Status));
            Assert.Equal(4, result.Score!.Net);
            var rows = matrix.ItemsSource!.Cast<TeamMatrixRow>().Skip(1).ToArray();
            Assert.Equal(["4", "Перевищено інтервал", "Бракує часу відмітки", "—"], rows.Select(row => row.Credit));
            Assert.Equal("09:10:00\n09:11:00", rows[0].Members[0]);

            edit = OpenRules();
            input = edit.FindControl<TextBox>("TeamControlInterval")!;
            Assert.Equal("1", input.Text);
            input.Text = "";
            await Save(edit);
            Assert.Null(Assert.Single(reopened.GetCompetitions()).Rogaine!.MaxTeamControlIntervalMinutes);
            Assert.Equal(21, reopened.GetTeamRogaineResult(race, id)!.Score!.Net);
            Assert.Equal(["4", "5", "12"], matrix.ItemsSource!.Cast<TeamMatrixRow>().Skip(1).Take(3).Select(row => row.Credit));
        }
        finally
        {
            window.Close();
        }

        RogaineRulesDialog OpenRules()
        {
            if (NativeMenu.GetMenu(window) is { } menu)
            {
                var results = Assert.Single(menu.Items.OfType<NativeMenuItem>(), item => item.Header == "Результати");
                var rules = Assert.Single(results.Menu!.Items.OfType<NativeMenuItem>(), item => item.Header == "Правила командного рогейну…");
                ((INativeMenuItemExporterEventsImplBridge)rules).RaiseClicked();
            }
            else
            {
                var rules = window.FindControl<MenuItem>("ResultScoringMenu")!;
                Assert.Equal("Правила командного рогейну…", rules.Header);
                rules.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            }
            return Assert.Single(window.OwnedWindows.OfType<RogaineRulesDialog>());
        }

        static async Task Save(RogaineRulesDialog edit)
        {
            Assert.Single(edit.GetVisualDescendants().OfType<Button>(), item => item.IsDefault).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        }
    }

    [Fact]
    public void ExistingTeamRulesMigrateWithTheIntervalDisabled()
    {
        var store = OpenStore();
        var race = store.AddCompetition("Командний", RaceDate, CompetitionFormat.TeamRogaine);
        var rules = new RogaineRules(90, 2, MaxOvertimeMinutes: 7);
        store.SetRogaineRules(race, rules);
        using (var connection = new SqliteConnection($"Data Source={DatabasePath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE rogaine_rules DROP COLUMN max_team_control_interval_minutes";
            command.ExecuteNonQuery();
        }

        store = OpenStore();
        Assert.Equal(rules, Assert.Single(store.GetCompetitions()).Rogaine);
    }

    [AvaloniaFact]
    public void StartsTeamSimulationFromTheMenuWithASingleMember()
    {
        var store = OpenStore();
        var race = store.AddCompetition("Командний", RaceDate, CompetitionFormat.TeamRogaine);
        var group = store.AddClass(race, "Група", store.AddCourse(race, "Дистанція", "41"));
        var team = store.SaveRogaineTeam(race, null, 1, "Соло", group, AddRoster(store, race, "Група", 1));
        var start = new TimeOnly(9, 0);
        store.SetTeamRogaineStart(race, start);
        var window = new MainWindow(store);
        window.Show();
        try
        {
            if (NativeMenu.GetMenu(window) is { } menu)
            {
                var testing = Assert.Single(menu.Items.OfType<NativeMenuItem>(), item => item.Header == "Тестування");
                var simulate = Assert.Single(testing.Menu!.Items.OfType<NativeMenuItem>(), item => item.Header == "Запустити симуляцію");
                Assert.True(simulate.IsEnabled);
                ((INativeMenuItemExporterEventsImplBridge)simulate).RaiseClicked();
            }
            else
            {
                var simulate = window.FindControl<MenuItem>("StartOrResumeSimulationMenu")!;
                Assert.True(simulate.IsEnabled);
                simulate.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            }

            Assert.NotNull(Assert.Single(store.GetReadouts(race)).SimulationRunId);
            var result = store.GetTeamRogaineResult(race, team)!;
            Assert.Equal(TeamRogaineResults.ResolveStart(RaceDate, start), result.Start);
            Assert.Equal(TeamRogaineStatus.Ok, result.Status);
            Assert.Equal(4, result.Score!.Net);
            Assert.True(window.FindControl<TeamRogaineDetails>("JournalTeamDetails")!.IsEffectivelyVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void JournalShowsAnUnreadTeamAndThenItsProgressAndControlMatrix()
    {
        var store = OpenStore();
        var race = store.AddCompetition("Командний", RaceDate, CompetitionFormat.TeamRogaine);
        var course = store.AddCourse(race, "Дистанція", "41 57 121", new CourseTimeLimit(30));
        var group = store.AddClass(race, "Група", course);
        var ids = AddRoster(store, race, "Група", 2);
        var id = store.SaveRogaineTeam(race, null, 1, "Обрій", group, ids);
        var time = new TimeOnly(9, 0);
        store.SetTeamRogaineStart(race, time);
        store.SetRogaineRules(race, new RogaineRules(PenaltyPerMinute: 2, MaxOvertimeMinutes: 2));
        store.UpdateControlPoint(race, Assert.Single(store.GetControlPoints(race), point => point.Code == 41), 10);
        var start = TeamRogaineResults.ResolveStart(RaceDate, time)!.Value;
        var window = new MainWindow(store);
        window.Show();
        try
        {
            var details = window.FindControl<TeamRogaineDetails>("JournalTeamDetails")!;
            Click("ReadoutsNav");
            Assert.True(details.IsEffectivelyVisible);
            Assert.Equal("Зчитано 0 із 2", Progress());

            Click("ParticipantsNav");
            var (run, _) = store.StartReadoutSimulation(race, new CardReadoutInput(1001, start.AddHours(1), null, start.AddMinutes(30),
                [new(41, start.AddMinutes(10)), new(121, start.AddMinutes(20))]));
            Click("ReadoutsNav");
            Assert.Equal("Зчитано 1 із 2", Progress());
            Assert.Equal("41", Matrix()[1].Control);
            Assert.Equal(["09:10:00", "…"], Matrix()[1].Members);

            Click("ParticipantsNav");
            store.AddSimulatedReadout(race, run, new CardReadoutInput(1002, start.AddHours(2), null, start.AddMinutes(25), [new(41, null)]));
            Click("ReadoutsNav");
            Assert.Equal("Зчитано 2 із 2", Progress());
            Assert.Equal("OK", details.FindControl<TextBlock>("TeamStatus")!.Text);
            Assert.Contains("Фініш 09:30:00", details.FindControl<TextBlock>("TeamTiming")!.Text);
            Assert.Equal("10", Matrix()[1].Credit);
            Assert.Equal("—", Matrix()[3].Credit);
            Assert.Equal(id, Assert.IsType<TeamJournalProgress>(window.FindControl<ComboBox>("TeamJournalPicker")!.SelectedItem).Team.Id);
            var grid = window.FindControl<DataGrid>("ReadoutsGrid")!;
            Assert.Contains("2 із 2", Assert.IsType<ReadoutListRow>(grid.SelectedItem).TeamProgressLabel);

            var status = details.FindControl<TextBlock>("TeamStatus")!;
            var score = details.FindControl<TextBlock>("TeamScore")!;
            Click("ParticipantsNav");
            store.AddSimulatedReadout(race, run,
                new CardReadoutInput(1002, start.AddHours(3), null, start.AddMinutes(32), [new(41, null)]));
            Click("ReadoutsNav");
            Assert.Equal("OK", status.Text);
            Assert.DoesNotContain("error", status.Classes);
            Assert.Contains("Штраф · 4", score.Text);
            Assert.Contains("Підсумок · 6", score.Text);

            Click("ParticipantsNav");
            store.AddSimulatedReadout(race, run,
                new CardReadoutInput(1002, start.AddHours(4), null, start.AddMinutes(32).AddSeconds(1), [new(41, null)]));
            Click("ReadoutsNav");
            Assert.Equal("Перевищення часу", status.Text);
            Assert.Contains("error", status.Classes);
            Assert.Equal("Бали за КП · 10", score.Text);

            window.FindControl<ToggleButton>("TeamJournalToggle")!.IsChecked = false;
            Assert.False(details.IsVisible);
            Assert.True(window.FindControl<ReadoutDetails>("JournalReadoutDetails")!.IsVisible);
        }
        finally
        {
            window.Close();
        }

        void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        string? Progress() => window.FindControl<TeamRogaineDetails>("JournalTeamDetails")!.FindControl<TextBlock>("TeamProgress")!.Text;
        TeamMatrixRow[] Matrix() => window.FindControl<TeamRogaineDetails>("JournalTeamDetails")!
            .FindControl<DataGrid>("TeamControlMatrix")!.ItemsSource!.Cast<TeamMatrixRow>().ToArray();
    }

    [AvaloniaFact]
    public void TeamReadoutMatrixKeepsMemberColumnsWithTheirTeam()
    {
        var store = OpenStore();
        var race = store.AddCompetition("Командний", RaceDate, CompetitionFormat.TeamRogaine);
        var group = store.AddClass(race, "Група", store.AddCourse(race, "Дистанція", "41"));
        var members = AddRoster(store, race, "Група", 4);
        var first = store.SaveRogaineTeam(race, null, 1, "Обрій", group, members[..2]);
        var second = store.SaveRogaineTeam(race, null, 2, "Компас", group, members[2..]);
        var window = new MainWindow(store);
        window.Show();
        try
        {
            var matrix = OpenMatrix(window);
            var column = MemberColumn(matrix);
            Assert.True(matrix.CanUserResizeColumns);
            Assert.True(matrix.CanUserReorderColumns);
            column.DisplayIndex = 3;
            column.Width = new(174);
            SelectTeam(window, second);
            Assert.All(matrix.Columns.Skip(2), item => Assert.Equal(120, item.Width.Value));
            SelectTeam(window, first);
            Assert.Equal(3, MemberColumn(matrix).DisplayIndex);
            Assert.Equal(174, MemberColumn(matrix).Width.Value);
        }
        finally
        {
            window.Close();
        }

        var reopened = new MainWindow(OpenStore());
        reopened.Show();
        try
        {
            var matrix = OpenMatrix(reopened);
            Assert.Equal(3, MemberColumn(matrix).DisplayIndex);
            Assert.Equal(174, MemberColumn(matrix).Width.Value);
        }
        finally
        {
            reopened.Close();
        }

        DataGridColumn MemberColumn(DataGrid matrix) =>
            Assert.Single(matrix.Columns, item => Equals(item.ColumnKey, $"member-{members[0]}"));

        static DataGrid OpenMatrix(MainWindow owner)
        {
            owner.FindControl<Button>("ReadoutsNav")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            return owner.FindControl<TeamRogaineDetails>("JournalTeamDetails")!.FindControl<DataGrid>("TeamControlMatrix")!;
        }

        static void SelectTeam(MainWindow owner, long id)
        {
            var picker = owner.FindControl<ComboBox>("TeamJournalPicker")!;
            picker.SelectedItem = Assert.Single(picker.Items.OfType<TeamJournalProgress>(), item => item.Team.Id == id);
        }
    }

    [AvaloniaFact]
    public async Task CreatesTeamFormatAndSavesStartAndFilteredSelectionInTheDesktopUi()
    {
        var store = OpenStore();
        var launcher = new MainWindow(store);
        launcher.Show();
        long race;
        try
        {
            Assert.False(launcher.FindControl<Button>("TeamRogaineNav")!.IsVisible);
            var creation = new CompetitionDialog(store);
            var pending = creation.ShowDialog<long?>(launcher);
            creation.FindControl<TextBox>("NameInput")!.Text = "Весняний рогейн";
            var formats = creation.FindControl<ComboBox>("CompetitionFormat")!;
            formats.SelectedItem = Assert.Single(formats.Items.OfType<ComboBoxItem>(), item => Equals(item.Content, "Командний рогейн"));
            var save = creation.FindControl<StackPanel>("FormatPanel")!;
            Assert.True(save.IsVisible);
            var createButton = Assert.Single(creation.GetVisualDescendants().OfType<Button>(), button => button.IsDefault);
            createButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            race = (await pending)!.Value;
        }
        finally
        {
            launcher.Close();
        }

        store.AddClass(race, "Відкрита", store.AddCourse(race, "КП", "41 51"));
        AddRoster(store, race, "Відкрита", 3);
        var window = new MainWindow(store);
        window.Show();
        try
        {
            Assert.True(window.FindControl<Button>("TeamRogaineNav")!.IsVisible);
            Assert.False(window.FindControl<Button>("StartProtocolNav")!.IsVisible);
            Assert.True(window.FindControl<MenuItem>("OpenLiveResultsMenu")!.IsEnabled);
            Assert.True(window.FindControl<MenuItem>("ExportResultsPdfMenu")!.IsEnabled);
            Click(window, "TeamRogaineNav");
            window.FindControl<TextBox>("TeamRogaineStart")!.Text = "9:45";
            Click(window, "SaveTeamRogaineStartButton");
            Assert.Equal(new TimeOnly(9, 45), store.GetTeamRogaineStart(race));

            Click(window, "AddRogaineTeamButton");
            var editor = Assert.Single(window.OwnedWindows.OfType<RogaineTeamDialog>());
            editor.FindControl<TextBox>("TeamName")!.Text = "Компас";
            Click(editor, "SaveTeamButton");
            Assert.True(editor.FindControl<TextBlock>("Error")!.IsVisible);
            var search = editor.FindControl<TextBox>("MemberSearch")!;
            var members = editor.FindControl<ListBox>("MemberPicker")!;
            search.Text = "1001";
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Single(members.Items.Cast<RogaineMemberChoice>()).IsSelected = true;
            search.Text = "1002";
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Single(members.Items.Cast<RogaineMemberChoice>()).IsSelected = true;
            Click(editor, "SaveTeamButton");
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var team = Assert.IsType<RogaineTeam>(window.FindControl<DataGrid>("RogaineTeamsGrid")!.SelectedItem);
            Assert.Equal("Компас", team.Name);
            Assert.Equal(2, Assert.Single(store.GetRogaineTeams(race)).MemberCount);

            Click(window, "EditRogaineTeamButton");
            var edit = Assert.Single(window.OwnedWindows.OfType<RogaineTeamDialog>());
            var choices = edit.FindControl<ListBox>("MemberPicker")!.Items.Cast<RogaineMemberChoice>().ToArray();
            Assert.Equal(2, choices.Count(item => item.IsSelected));
            choices.First(item => item.IsSelected).IsSelected = false;
            Click(edit, "SaveTeamButton");
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Equal(1, Assert.Single(store.GetRogaineTeams(race)).MemberCount);
        }
        finally
        {
            window.Close();
        }

        static void Click(Window window, string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static long[] AddRoster(EventStore store, long race, string group, int count)
    {
        store.AddParticipants(race, Enumerable.Range(1, count).Select(number => new ParticipantRow
        {
            FamilyName = $"Учасник {number:00}", GivenName = "Тест", ClassName = group, Chip = (1000 + number).ToString()
        }).ToArray());
        return store.GetParticipants(race).Select(item => item.Id).ToArray();
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
