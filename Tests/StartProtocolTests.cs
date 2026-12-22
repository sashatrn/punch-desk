using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;
using PunchDesk.Views;
using Xunit;

namespace PunchDesk.Tests;

public sealed class StartProtocolTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("punchdesk-start-protocol-");
    private string DatabasePath => Path.Combine(_directory.FullName, "test.db");

    [Fact]
    public void AutomaticDrawRespectsCapacityAndSharedFirstControlAndKeepsOtherGroups()
    {
        var (store, race) = CreateCompetition();
        var initial = store.GetStartProtocol(race);
        var groups = initial.Entries.Where(entry => entry.Group != "Раніше").Select(entry => entry.GroupId).ToHashSet();
        var assignments = StartDraw.Generate(initial, groups, new TimeOnly(10, 0), 120, 60, 2, new Random(13));

        Assert.Equal(5, assignments.Length);
        Assert.Empty(StartDraw.FindConflicts(initial, assignments, 2));
        Assert.All(store.GetStartProtocol(race).Entries.Where(entry => entry.Group != "Раніше"), entry => Assert.Null(entry.Time));
        store.SaveStartProtocol(initial, groups, assignments, 2);

        var saved = new EventStore(DatabasePath).GetStartProtocol(race);
        Assert.Equal(new TimeOnly(10, 0), Assert.Single(saved.Entries, entry => entry.Group == "Раніше").Time);
        Assert.Equal([new TimeOnly(10, 1), new TimeOnly(10, 3)], Times("А"));
        Assert.Equal([new TimeOnly(10, 2)], Times("Б"));
        Assert.Equal([new TimeOnly(10, 0), new TimeOnly(10, 2)], Times("В"));
        Assert.Empty(store.GetReadouts(race));

        TimeOnly[] Times(string group) => saved.Entries.Where(entry => entry.Group == group)
            .Select(entry => entry.Time!.Value).Order().ToArray();
    }

    [Fact]
    public void ExistingStartProtocolEnablesSeparationWhenUpgraded()
    {
        var (_, race) = CreateCompetition();
        using (var connection = new SqliteConnection($"Data Source={DatabasePath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE start_protocol_preferences SET parallel_limit = 3;
                ALTER TABLE start_protocol_preferences DROP COLUMN separate_shared_first_control;
                """;
            command.ExecuteNonQuery();
        }

        var upgraded = new EventStore(DatabasePath).GetStartProtocol(race);
        Assert.True(upgraded.SeparateSharedFirstControl);
        Assert.Equal(3, upgraded.ParallelLimit);
        Assert.Equal(new TimeOnly(10, 0), Assert.Single(upgraded.Entries, entry => entry.Group == "Раніше").Time);
    }

    [AvaloniaFact]
    public async Task AutomaticDrawCanAllowSharedFirstControlAndRetainsStartLimit()
    {
        var (store, race) = CreateCompetition();
        var window = new MainWindow(store);
        window.Show();
        try
        {
            Click(window, "StartProtocolNav");
            Click(window, "AutomaticStartDrawButton");
            var dialog = Assert.Single(window.OwnedWindows.OfType<StartDrawDialog>());
            var separate = dialog.FindControl<CheckBox>("SeparateSharedFirstControl")!;
            var groups = dialog.FindControl<ListBox>("Groups")!;
            foreach (var group in groups.ItemsSource!.Cast<StartDrawGroup>().Where(group => group.Name is "А" or "Б"))
                groups.SelectedItems!.Add(group);

            var preview = dialog.FindControl<DataGrid>("Preview")!;
            var apply = dialog.FindControl<Button>("ApplyButton")!;
            var slotMinutes = dialog.FindControl<NumericUpDown>("SlotMinutes")!;
            var intervalMinutes = dialog.FindControl<NumericUpDown>("IntervalMinutes")!;
            Assert.Equal(1, slotMinutes.Value);
            Assert.Equal(2, intervalMinutes.Value);
            Assert.True(separate.IsChecked);
            Click(dialog, "GenerateButton");
            Assert.DoesNotContain(preview.ItemsSource!.Cast<StartPreviewRow>(), row => row.TimeText == "10:00");

            separate.IsChecked = false;
            Assert.Empty(preview.ItemsSource!.Cast<StartPreviewRow>());
            Assert.False(apply.IsEnabled);
            slotMinutes.Text = 0.5m.ToString(slotMinutes.NumberFormat);
            intervalMinutes.Text = 1.5m.ToString(intervalMinutes.NumberFormat);
            Click(dialog, "GenerateButton");
            Assert.Equal("А", Assert.Single(preview.ItemsSource!.Cast<StartPreviewRow>(), row => row.TimeText == "10:00").Group);
            Assert.Equal("А", Assert.Single(preview.ItemsSource!.Cast<StartPreviewRow>(), row => row.TimeText == "10:01:30").Group);
            var other = Assert.Single(preview.ItemsSource!.Cast<StartPreviewRow>(), row => row.Group == "Б");
            Assert.Equal("10:00:30", other.TimeText);
            other.TimeText = "10:00";
            Assert.False(apply.IsEnabled);
            Assert.Equal(["10:00 — стартують 3, ліміт 2."], dialog.FindControl<ItemsControl>("Problems")!.ItemsSource!.Cast<string>());
            other.TimeText = "10:00:30";
            Assert.True(apply.IsEnabled);
            Click(dialog, "ApplyButton");
            await FlushUi();

            var saved = new EventStore(DatabasePath).GetStartProtocol(race);
            Assert.False(saved.SeparateSharedFirstControl);
            Assert.Equal(2, saved.Entries.Count(entry => entry.Time == new TimeOnly(10, 0) && entry.FirstControlCode == 31));

            Click(window, "ManualStartDrawButton");
            var manual = Assert.Single(window.OwnedWindows.OfType<StartDrawDialog>());
            var manualGroups = manual.FindControl<ListBox>("Groups")!;
            manualGroups.SelectedItem = Assert.Single(manualGroups.ItemsSource!.Cast<StartDrawGroup>(), group => group.Name == "А");
            Click(manual, "GenerateButton");
            Assert.True(manual.FindControl<Button>("ApplyButton")!.IsEnabled);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray())
                dialog.Close();
            window.Close();
        }
    }

    [Fact]
    public void CompactDrawStartsEliteEarlyAndShortensThe101PersonSchedule()
    {
        var store = new EventStore(DatabasePath);
        var race = store.AddTestCompetition("Тренувальний старт", new DateOnly(2027, 4, 17));
        store.AddParticipants(race, [new ParticipantRow { FamilyName = "Новий", GivenName = "Ігор", ClassName = "Аматори" }]);
        var protocol = store.GetStartProtocol(race);
        var groups = protocol.Entries.Select(entry => entry.GroupId).ToHashSet();
        var elite = protocol.Entries.Where(entry => entry.Group == "Еліта").Select(entry => entry.ParticipantId).ToHashSet();
        var eliteGroup = protocol.Entries.First(entry => elite.Contains(entry.ParticipantId)).GroupId;
        var start = new TimeOnly(10, 0);

        var fixedDraw = StartDraw.Generate(protocol, groups, start, 120, 60, 2, new Random(13), separateSharedFirstControl: false);
        Assert.Equal(new TimeOnly(11, 18), fixedDraw[^1].Time);
        Assert.Equal(new TimeOnly(10, 40), fixedDraw.First(assignment => elite.Contains(assignment.ParticipantId)).Time);
        var prioritized = StartDraw.Generate(protocol, groups, start, 120, 60, 2, new Random(13), separateSharedFirstControl: false,
            groupPriority: [eliteGroup]);
        Assert.Equal(start, prioritized.First(assignment => elite.Contains(assignment.ParticipantId)).Time);

        var compact = StartDraw.Generate(protocol, groups, start, 120, 60, 2, new Random(13), separateSharedFirstControl: false,
            compact: true, groupPriority: [eliteGroup]);
        Assert.Equal(101, compact.Length);
        Assert.Equal(start, compact.First(assignment => elite.Contains(assignment.ParticipantId)).Time);
        Assert.Equal(new TimeOnly(10, 50), compact[^1].Time);
        Assert.Empty(StartDraw.FindConflicts(protocol, compact, 2, separateSharedFirstControl: false, minimumGroupIntervalSeconds: 120));

        var separated = StartDraw.Generate(protocol, groups, start, 120, 60, 2, new Random(13), compact: true);
        Assert.Equal(101, separated.Select(assignment => assignment.Time).Distinct().Count());
        Assert.Empty(StartDraw.FindConflicts(protocol, separated, 2, minimumGroupIntervalSeconds: 120));
    }

    [Fact]
    public void CompactDrawKeepsExistingStartsAndValidatesEditedMinimumIntervals()
    {
        var (store, race) = CreateCompetition();
        var initial = store.GetStartProtocol(race);
        var group = initial.Entries.First(entry => entry.Group == "А").GroupId;
        var draft = StartDraw.Generate(initial, [group], new TimeOnly(10, 0), 90, 60, 2, new Random(13), compact: true);
        Assert.Equal([new TimeOnly(10, 1), new TimeOnly(10, 3)], draft.Select(assignment => assignment.Time));
        draft[1] = draft[1] with { Time = new TimeOnly(10, 2) };
        Assert.Contains("00:01:30", Assert.Single(StartDraw.FindConflicts(initial, draft, 2, minimumGroupIntervalSeconds: 90)));
        Assert.Throws<RegistrationException>(() => store.SaveStartProtocol(initial, [group], draft, 2, minimumGroupIntervalSeconds: 90));
        Assert.Equal("Раніше", Assert.Single(store.GetStartProtocol(race).Entries, entry => entry.Time.HasValue).Group);
    }

    [Fact]
    public void EditingOneStartChecksTheCurrentScheduleAndRejectsStaleEdits()
    {
        var (store, race) = CreateCompetition();
        var entries = store.GetStartProtocol(race).Entries;
        var groupA = entries.Where(entry => entry.Group == "А").ToArray();
        var groupB = Assert.Single(entries, entry => entry.Group == "Б");
        var groupV = entries.First(entry => entry.Group == "В");
        var first = new TimeOnly(10, 0);
        var next = new TimeOnly(10, 1);

        Assert.Contains("спільний перший КП 31", Assert.Throws<RegistrationException>(
            () => store.SetParticipantStart(race, groupA[0], first)).Message);
        store.SetParticipantStart(race, groupV, first);
        Assert.Contains("ліміт 2", Assert.Throws<RegistrationException>(() => store.SetParticipantStart(race, groupB, first)).Message);
        store.SetParticipantStart(race, groupA[0], next);
        Assert.Contains("одночасний старт у групі", Assert.Throws<RegistrationException>(
            () => store.SetParticipantStart(race, groupA[1], next)).Message);
        Assert.Contains("Дані учасника змінилися", Assert.Throws<RegistrationException>(
            () => store.SetParticipantStart(race, groupA[0], new TimeOnly(10, 3))).Message);

        var saved = new EventStore(DatabasePath).GetStartProtocol(race).Entries;
        Assert.Equal(next, Assert.Single(saved, entry => entry.ParticipantId == groupA[0].ParticipantId).Time);
        Assert.Null(Assert.Single(saved, entry => entry.ParticipantId == groupA[1].ParticipantId).Time);
        Assert.Null(Assert.Single(saved, entry => entry.ParticipantId == groupB.ParticipantId).Time);
        Assert.Equal(2, saved.Count(entry => entry.Time == first));
    }

    [AvaloniaFact]
    public async Task StartProtocolFiltersAndEditsAStartTimeInTheGrid()
    {
        var (store, race) = CreateCompetition();
        var window = new MainWindow(store);
        window.Show();
        try
        {
            store.AddParticipants(race, [new ParticipantRow { FamilyName = "Свіжий", GivenName = "Іван", ClassName = "А" }]);
            Click(window, "StartProtocolNav");
            var grid = window.FindControl<DataGrid>("StartProtocolGrid")!;
            var search = window.FindControl<TextBox>("StartProtocolSearch")!;
            var withoutStart = window.FindControl<CheckBox>("WithoutStartTime")!;
            var error = window.FindControl<TextBlock>("StartTimeError")!;
            Assert.Equal(7, Visible().Length);
            Assert.Equal(new TimeOnly(10, 0), Visible()[0].Time);

            withoutStart.IsChecked = true;
            Assert.Equal(6, Visible().Length);
            Assert.All(Visible(), entry => Assert.Null(entry.Time));
            search.Text = "іван СВІЖ";
            await FlushUi();
            var added = Assert.Single(Visible());
            Assert.Equal("Свіжий Іван", added.Participant);
            Assert.Null(added.Time);

            var editor = await Edit("—", doubleClick: true);
            editor.Text = "25:00";
            window.KeyPress(Key.Enter, default, PhysicalKey.Enter, "");
            await FlushUi();
            Assert.Contains("форматі", error.Text);
            editor.Text = "10:00";
            window.KeyPress(Key.Enter, default, PhysicalKey.Enter, "");
            await FlushUi();
            Assert.Contains("спільний перший КП 31", error.Text);
            Assert.Null(SavedTime());

            editor.Text = "10:01:30";
            window.KeyPress(Key.Enter, default, PhysicalKey.Enter, "");
            await FlushUi();
            Assert.False(error.IsVisible);
            Assert.Empty(Visible());
            Assert.Equal(new TimeOnly(10, 1, 30), SavedTime());

            withoutStart.IsChecked = false;
            Assert.Equal("10:01:30", Assert.Single(Visible()).TimeLabel);
            editor = await Edit("10:01:30");
            editor.Text = "10:03";
            window.KeyPress(Key.Escape, default, PhysicalKey.Escape, "");
            await FlushUi();
            Assert.Equal(new TimeOnly(10, 1, 30), SavedTime());
            Assert.Equal("10:01:30", Assert.Single(Visible()).TimeLabel);

            editor = await Edit("10:01:30");
            editor.Text = "10:02";
            window.KeyPress(Key.Enter, default, PhysicalKey.Enter, "");
            await FlushUi();
            Assert.Equal(new TimeOnly(10, 2), SavedTime());
            Assert.Equal("10:02", Assert.Single(Visible()).TimeLabel);

            StartProtocolEntry[] Visible() => grid.ItemsSource!.Cast<StartProtocolEntry>().ToArray();
            TimeOnly? SavedTime() => Assert.Single(store.GetStartProtocol(race).Entries, entry => entry.ParticipantId == added.ParticipantId).Time;

            async Task<TextBox> Edit(string displayedTime, bool doubleClick = false)
            {
                await FlushUi();
                var label = Assert.Single(grid.GetVisualDescendants().OfType<TextBlock>(), block => block.Text == displayedTime);
                var point = label.TranslatePoint(new Rect(label.Bounds.Size).Center, window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                if (doubleClick)
                {
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                }
                else
                    Assert.True(grid.BeginEdit());
                await FlushUi();
                return Assert.Single(grid.GetVisualDescendants().OfType<TextBox>());
            }
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void ApplyRejectsStaleSelectionsAndNewConflictsWithoutSavingAnyDraftTimes()
    {
        var (store, race) = CreateCompetition();
        var initial = store.GetStartProtocol(race);
        var groupA = initial.Entries.First(entry => entry.Group == "А").GroupId;
        var groupB = initial.Entries.First(entry => entry.Group == "Б").GroupId;
        var draft = StartDraw.Generate(initial, [groupA], new TimeOnly(10, 1), 120, null, 2, new Random(13));
        var other = Assert.Single(initial.Entries, entry => entry.GroupId == groupB);
        store.SaveStartProtocol(initial, [groupB], [new StartAssignment(other.ParticipantId, new TimeOnly(10, 1))], 2);
        var conflict = Assert.Throws<RegistrationException>(() => store.SaveStartProtocol(initial, [groupA], draft, 2));
        Assert.Contains("перший КП 31", conflict.Message);
        Assert.All(store.GetStartProtocol(race).Entries.Where(entry => entry.GroupId == groupA), entry => Assert.Null(entry.Time));

        store.AddParticipants(race, [new ParticipantRow { FamilyName = "Новий", GivenName = "Ігор", ClassName = "А" }]);
        var stale = Assert.Throws<RegistrationException>(() => store.SaveStartProtocol(initial, [groupA], draft, 2));
        Assert.Contains("змінилися", stale.Message);
        Assert.All(store.GetStartProtocol(race).Entries.Where(entry => entry.GroupId == groupA), entry => Assert.Null(entry.Time));
    }

    [Fact]
    public void ManualPreviewReportsCapacityAndDrawCannotWrapIntoTheNextDay()
    {
        var (store, race) = CreateCompetition();
        var initial = store.GetStartProtocol(race);
        var group = initial.Entries.First(entry => entry.Group == "В").GroupId;
        var draft = StartDraw.Generate(initial, [group], new TimeOnly(10, 0), 120, null, 1, new Random(13));

        Assert.Equal(["10:00 — стартують 2, ліміт 1."], StartDraw.FindConflicts(initial, draft, 1));
        Assert.Throws<RegistrationException>(() => store.SaveStartProtocol(initial, [group], draft, 1));
        Assert.Throws<RegistrationException>(() => StartDraw.Generate(initial, [group], new TimeOnly(23, 59), 120, 60, 2, new Random(13)));
        Assert.Single(store.GetStartProtocol(race).Entries, entry => entry.Time.HasValue);
    }

    [AvaloniaFact]
    public async Task AutomaticDrawSavesTheWholePriorityOrderOnlyWhenApplied()
    {
        var (store, race) = CreateCompetition();
        var window = new MainWindow(store);
        window.Show();
        try
        {
            Click(window, "StartProtocolNav");
            Click(window, "AutomaticStartDrawButton");
            var automatic = Assert.Single(window.OwnedWindows.OfType<StartDrawDialog>());
            var groups = automatic.FindControl<ListBox>("Groups")!;
            for (var move = 0; move < 2; move++)
            {
                await FlushUi();
                MoveGroupPriority(groups, "Б", "RaiseGroupPriorityButton");
            }

            var savedGroups = groups.Items.Cast<StartDrawGroup>().ToArray();
            Assert.Equal(["Б", "А", "В", "Раніше"], savedGroups.Select(group => group.Name));
            groups.SelectedItems!.Add(Assert.Single(savedGroups, group => group.Name == "А"));
            Click(automatic, "GenerateButton");
            Assert.Empty(store.GetStartProtocol(race).GroupPriority);
            Click(automatic, "ApplyButton");
            await FlushUi();

            var reopenedStore = new EventStore(DatabasePath);
            var savedOrder = savedGroups.Select(group => group.Id).ToArray();
            Assert.Equal(savedOrder, reopenedStore.GetStartProtocol(race).GroupPriority);

            var course = store.GetCourses(race).First();
            store.AddClass(race, "Нова група", course.Id);
            store.AddParticipants(race, [new ParticipantRow { FamilyName = "Новий", GivenName = "Ігор", ClassName = "Нова група" }]);
            Click(window, "AutomaticStartDrawButton");
            var reopened = Assert.Single(window.OwnedWindows.OfType<StartDrawDialog>());
            var reopenedGroups = reopened.FindControl<ListBox>("Groups")!;
            Assert.Equal(["Б", "А", "В", "Раніше", "Нова група"], reopenedGroups.Items.Cast<StartDrawGroup>().Select(group => group.Name));
            await FlushUi();
            MoveGroupPriority(reopenedGroups, "Б", "LowerGroupPriorityButton");
            Assert.Equal("А", reopenedGroups.Items.Cast<StartDrawGroup>().First().Name);
            Click(reopened, "CancelButton");
            await FlushUi();
            Assert.Equal(savedOrder, reopenedStore.GetStartProtocol(race).GroupPriority);

            Click(window, "ManualStartDrawButton");
            var manual = Assert.Single(window.OwnedWindows.OfType<StartDrawDialog>());
            var manualGroups = manual.FindControl<ListBox>("Groups")!;
            manualGroups.SelectedItem = Assert.Single(manualGroups.Items.Cast<StartDrawGroup>(), group => group.Name == "В");
            Click(manual, "GenerateButton");
            Assert.True(manual.FindControl<Button>("ApplyButton")!.IsEnabled);
            Click(manual, "ApplyButton");
            await FlushUi();
            Assert.False(manual.IsVisible);
            Assert.Equal(savedOrder, reopenedStore.GetStartProtocol(race).GroupPriority);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray())
                dialog.Close();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task StartProtocolPagePreviewsAutomaticDrawAndAppliesEditedManualTimes()
    {
        var (store, race) = CreateCompetition();
        var window = new MainWindow(store);
        window.Show();
        try
        {
            Click(window, "StartProtocolNav");
            Assert.True(window.FindControl<Grid>("StartProtocolPage")!.IsVisible);
            var saved = window.FindControl<DataGrid>("StartProtocolGrid")!;
            Assert.Single(saved.ItemsSource!.Cast<StartProtocolEntry>(), entry => entry.Time.HasValue);

            Click(window, "AutomaticStartDrawButton");
            var automatic = Assert.Single(window.OwnedWindows.OfType<StartDrawDialog>());
            var autoGroups = automatic.FindControl<ListBox>("Groups")!;
            var autoPreview = automatic.FindControl<DataGrid>("Preview")!;
            var autoApply = automatic.FindControl<Button>("ApplyButton")!;
            Click(automatic, "SelectAllGroupsButton");
            Assert.Equal(autoGroups.ItemCount, autoGroups.SelectedItems!.Count);
            Click(automatic, "GenerateButton");
            Assert.Equal(6, autoPreview.ItemsSource!.Cast<StartPreviewRow>().Count());
            Assert.True(autoApply.IsEnabled);
            Click(automatic, "ClearGroupSelectionButton");
            Assert.Empty(autoGroups.SelectedItems);
            Assert.Empty(autoPreview.ItemsSource!.Cast<StartPreviewRow>());
            Assert.False(autoApply.IsEnabled);

            foreach (var group in autoGroups.ItemsSource!.Cast<StartDrawGroup>().Where(group => group.Name is "А" or "Б"))
                autoGroups.SelectedItems.Add(group);
            var compact = automatic.FindControl<CheckBox>("CompactStart")!;
            Assert.False(compact.IsChecked);
            compact.IsChecked = true;
            for (var move = 0; move < 2; move++)
            {
                await FlushUi();
                MoveGroupPriority(autoGroups, "Б", "RaiseGroupPriorityButton");
            }
            Assert.Equal("Б", autoGroups.Items.Cast<StartDrawGroup>().First().Name);
            Assert.Equal(["А", "Б"], autoGroups.SelectedItems.Cast<StartDrawGroup>().Select(group => group.Name).Order());

            Click(automatic, "GenerateButton");
            var automaticRows = autoPreview.ItemsSource!.Cast<StartPreviewRow>().ToArray();
            Assert.Equal(3, automaticRows.Length);
            Assert.True(autoApply.IsEnabled);
            var windows = automatic.FindControl<DataGrid>("GroupWindows")!;
            Assert.Equal(2, windows.ItemsSource!.Cast<StartGroupWindow>().Count());
            var groupAWindow = Assert.Single(windows.ItemsSource!.Cast<StartGroupWindow>(), window => window.Group == "А");
            Assert.Equal("10:02", groupAWindow.FirstLabel);
            Assert.Equal("10:04", groupAWindow.LastLabel);
            Assert.Single(automaticRows, row => row.Group == "А" && row.TimeText == "10:04").TimeText = "10:05";
            Assert.Equal("10:05", Assert.Single(windows.ItemsSource!.Cast<StartGroupWindow>(), window => window.Group == "А").LastLabel);
            Click(automatic, "CancelButton");
            await FlushUi();
            Assert.Single(store.GetStartProtocol(race).Entries, entry => entry.Time.HasValue);

            Click(window, "ManualStartDrawButton");
            var manual = Assert.Single(window.OwnedWindows.OfType<StartDrawDialog>());
            await FlushUi();
            Assert.False(manual.FindControl<StackPanel>("GroupSelectionActions")!.IsVisible);
            var manualGroups = manual.FindControl<ListBox>("Groups")!;
            manualGroups.SelectedItem = Assert.Single(manualGroups.ItemsSource!.Cast<StartDrawGroup>(), group => group.Name == "А");
            Click(manual, "GenerateButton");
            var preview = manual.FindControl<DataGrid>("Preview")!;
            var apply = manual.FindControl<Button>("ApplyButton")!;
            Assert.False(apply.IsEnabled);
            Assert.Contains(manual.FindControl<ItemsControl>("Problems")!.ItemsSource!.Cast<string>(), error => error.Contains("перший КП 31"));
            await FlushUi();
            var firstTime = Assert.Single(preview.GetVisualDescendants().OfType<TextBlock>(), label => label.Text == "10:00");
            var point = firstTime.TranslatePoint(new Rect(firstTime.Bounds.Size).Center, manual)!.Value;
            manual.MouseDown(point, MouseButton.Left);
            manual.MouseUp(point, MouseButton.Left);
            await FlushUi();
            Assert.Equal(0, preview.SelectedIndex);
            Assert.True(preview.BeginEdit());
            await FlushUi();
            var editor = Assert.Single(preview.GetVisualDescendants().OfType<TextBox>());
            editor.Text = "10:01";
            Assert.True(preview.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true));
            Assert.True(apply.IsEnabled);
            var earlier = Assert.IsType<StartPreviewRow>(preview.SelectedItem);
            Click(manual, "MoveLaterButton");
            Assert.Equal("10:02", earlier.TimeText);
            Assert.Single(store.GetStartProtocol(race).Entries, entry => entry.Time.HasValue);
            Click(manual, "ApplyButton");
            await FlushUi();
            Assert.False(manual.IsVisible);
            Assert.Equal(3, saved.ItemsSource!.Cast<StartProtocolEntry>().Count(entry => entry.Time.HasValue));
            Assert.Equal(new TimeOnly(10, 2), Assert.Single(new EventStore(DatabasePath).GetStartProtocol(race).Entries,
                entry => entry.ParticipantId == earlier.ParticipantId).Time);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray())
                dialog.Close();
            window.Close();
        }
    }

    private (EventStore Store, long Race) CreateCompetition()
    {
        var store = new EventStore(DatabasePath);
        var race = store.AddCompetition("Весняний старт", new DateOnly(2027, 4, 17));
        store.AddCourse(race, "Середня", "31 41");
        store.AddCourse(race, "Довга", "31 42");
        store.AddCourse(race, "Коротка", "33 43");
        var courses = store.GetCourses(race).ToDictionary(course => course.Name, course => course.Id);
        store.AddClass(race, "А", courses["Середня"]);
        store.AddClass(race, "Б", courses["Довга"]);
        store.AddClass(race, "В", courses["Коротка"]);
        store.AddClass(race, "Раніше", courses["Довга"]);
        store.AddParticipants(race, [Participant("Тестовий", "Раніше"), Participant("Коваль", "А"), Participant("Бондар", "А"),
            Participant("Кравець", "Б"), Participant("Зелений", "В"), Participant("Марчук", "В")]);
        var initial = store.GetStartProtocol(race);
        var preserved = Assert.Single(initial.Entries, entry => entry.Group == "Раніше");
        store.SaveStartProtocol(initial, [preserved.GroupId], [new StartAssignment(preserved.ParticipantId, new TimeOnly(10, 0))], 2);
        return (store, race);

        static ParticipantRow Participant(string family, string group) => new()
        { FamilyName = family, GivenName = "Ірина", ClassName = group };
    }

    private static void Click(Window window, string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void MoveGroupPriority(ListBox groups, string groupName, string buttonName)
    {
        var button = Assert.Single(groups.GetVisualDescendants().OfType<Button>(),
            control => control.Name == buttonName && control.CommandParameter is StartDrawGroup group && group.Name == groupName);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static async Task FlushUi() => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

    public void Dispose() => _directory.Delete(recursive: true);
}
