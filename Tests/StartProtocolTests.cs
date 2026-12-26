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
using PunchDesk.Reports;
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
    public async Task AutomaticDrawShowsCapacityWarningsAndSavesConflictingStarts()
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
            var groups = dialog.FindControl<ItemsControl>("AutomaticGroups")!;
            await FlushUi();
            ToggleDrawGroup(dialog, groups, "А");
            ToggleDrawGroup(dialog, groups, "Б");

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
            var laterStarter = Assert.Single(preview.ItemsSource!.Cast<StartPreviewRow>(), row => row.TimeText == "10:01:30");
            Assert.Equal("А", laterStarter.Group);
            var other = Assert.Single(preview.ItemsSource!.Cast<StartPreviewRow>(), row => row.Group == "Б");
            Assert.Equal("10:00:30", other.TimeText);
            other.TimeText = "10:00";
            Assert.True(apply.IsEnabled);
            var problems = dialog.FindControl<ItemsControl>("Problems")!;
            Assert.Equal(["10:00 — стартують 3, ліміт 2."], problems.ItemsSource!.Cast<string>());
            laterStarter.TimeText = "25:00";
            Assert.False(apply.IsEnabled);
            Assert.Contains("10:00 — стартують 3, ліміт 2.", problems.ItemsSource!.Cast<string>());
            laterStarter.TimeText = "10:01:30";
            Assert.True(apply.IsEnabled);
            Click(dialog, "ApplyButton");
            await FlushUi();

            var saved = new EventStore(DatabasePath).GetStartProtocol(race);
            Assert.False(saved.SeparateSharedFirstControl);
            Assert.Equal(3, saved.Entries.Count(entry => entry.Time == new TimeOnly(10, 0) && entry.FirstControlCode == 31));
            Assert.Equal(["10:00 — стартують 3, ліміт 2."], window.FindControl<ItemsControl>("StartConflicts")!.ItemsSource!.Cast<string>());

            Click(window, "ManualStartDrawButton");
            var manual = Assert.Single(window.OwnedWindows.OfType<StartDrawDialog>());
            Assert.Equal(["10:00 — стартують 3, ліміт 2."], manual.FindControl<ItemsControl>("Problems")!.ItemsSource!.Cast<string>());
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
    public void CompactDrawKeepsMinimumIntervalWarningsAfterSaving()
    {
        var (store, race) = CreateCompetition();
        var initial = store.GetStartProtocol(race);
        var group = initial.Entries.First(entry => entry.Group == "А").GroupId;
        var draft = StartDraw.Generate(initial, [group], new TimeOnly(10, 0), 90, 60, 2, new Random(13), compact: true);
        Assert.Equal([new TimeOnly(10, 1), new TimeOnly(10, 3)], draft.Select(assignment => assignment.Time));
        draft[1] = draft[1] with { Time = new TimeOnly(10, 2) };
        Assert.Contains("00:01:30", Assert.Single(StartDraw.FindConflicts(initial, draft, 2, minimumGroupIntervalSeconds: 90)));
        store.SaveStartProtocol(initial, [group], draft, 2, minimumGroupIntervalSeconds: 90);

        var saved = new EventStore(DatabasePath).GetStartProtocol(race);
        Assert.Equal(new TimeOnly(10, 0), Assert.Single(saved.Entries, entry => entry.Group == "Раніше").Time);
        Assert.Contains("00:01:30", Assert.Single(StartDraw.FindConflicts(saved, [], saved.ParallelLimit)));
        var changed = Assert.Single(saved.Entries, entry => entry.ParticipantId == draft[1].ParticipantId);
        store.SetParticipantStart(race, changed, new TimeOnly(10, 3));
        var resolved = store.GetStartProtocol(race);
        Assert.Equal(90, resolved.GroupMinimumIntervals[group]);
        Assert.Empty(StartDraw.FindConflicts(resolved, [], resolved.ParallelLimit));
    }

    [Fact]
    public void EditingOneStartAllowsConflictsAndRejectsStaleEdits()
    {
        var (store, race) = CreateCompetition();
        var entries = store.GetStartProtocol(race).Entries;
        var groupA = entries.Where(entry => entry.Group == "А").ToArray();
        var groupB = Assert.Single(entries, entry => entry.Group == "Б");
        var groupV = entries.First(entry => entry.Group == "В");
        var first = new TimeOnly(10, 0);

        store.SetParticipantStart(race, groupA[0], first);
        store.SetParticipantStart(race, groupV, first);
        store.SetParticipantStart(race, groupB, first);
        store.SetParticipantStart(race, groupA[1], first);
        Assert.Contains("Дані учасника змінилися", Assert.Throws<RegistrationException>(
            () => store.SetParticipantStart(race, groupA[0], new TimeOnly(10, 3))).Message);

        var saved = new EventStore(DatabasePath).GetStartProtocol(race);
        Assert.Equal(5, saved.Entries.Count(entry => entry.Time == first));
        var warnings = StartDraw.FindConflicts(saved, [], saved.ParallelLimit);
        Assert.Contains(warnings, warning => warning.Contains("ліміт 2"));
        Assert.Contains(warnings, warning => warning.Contains("одночасний старт у групі"));
        Assert.Contains(warnings, warning => warning.Contains("спільний перший КП 31"));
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
            var conflictsPanel = window.FindControl<ScrollViewer>("StartConflictsPanel")!;
            var conflicts = window.FindControl<ItemsControl>("StartConflicts")!;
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
            Assert.False(error.IsVisible);
            Assert.Empty(Visible());
            Assert.Equal(new TimeOnly(10, 0), SavedTime());
            Assert.True(conflictsPanel.IsVisible);
            Assert.Contains("спільний перший КП 31", Assert.Single(conflicts.ItemsSource!.Cast<string>()));

            withoutStart.IsChecked = false;
            Assert.Equal("10:00", Assert.Single(Visible()).TimeLabel);
            Assert.True(conflictsPanel.IsVisible);
            editor = await Edit("10:00");
            editor.Text = "10:03";
            window.KeyPress(Key.Escape, default, PhysicalKey.Escape, "");
            await FlushUi();
            Assert.Equal(new TimeOnly(10, 0), SavedTime());
            Assert.True(conflictsPanel.IsVisible);

            Click(window, "ParticipantsNav");
            Click(window, "StartProtocolNav");
            Assert.True(conflictsPanel.IsVisible);
            editor = await Edit("10:00");
            editor.Text = "10:02:30";
            window.KeyPress(Key.Enter, default, PhysicalKey.Enter, "");
            await FlushUi();
            Assert.Equal(new TimeOnly(10, 2, 30), SavedTime());
            Assert.Equal("10:02:30", Assert.Single(Visible()).TimeLabel);
            Assert.False(conflictsPanel.IsVisible);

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
    public void ApplyAllowsNewConflictsAndRejectsStaleSelections()
    {
        var (store, race) = CreateCompetition();
        var initial = store.GetStartProtocol(race);
        var groupA = initial.Entries.First(entry => entry.Group == "А").GroupId;
        var groupB = initial.Entries.First(entry => entry.Group == "Б").GroupId;
        var draft = StartDraw.Generate(initial, [groupA], new TimeOnly(10, 1), 120, null, 2, new Random(13));
        var other = Assert.Single(initial.Entries, entry => entry.GroupId == groupB);
        store.SaveStartProtocol(initial, [groupB], [new StartAssignment(other.ParticipantId, new TimeOnly(10, 1))], 2);
        store.SaveStartProtocol(initial, [groupA], draft, 2);
        var saved = store.GetStartProtocol(race);
        Assert.Contains("перший КП 31", Assert.Single(StartDraw.FindConflicts(saved, [], saved.ParallelLimit)));

        store.AddParticipants(race, [new ParticipantRow { FamilyName = "Новий", GivenName = "Ігор", ClassName = "А" }]);
        var stale = Assert.Throws<RegistrationException>(() => store.SaveStartProtocol(saved, [groupA], draft, 2));
        Assert.Contains("змінилися", stale.Message);
        Assert.Null(Assert.Single(store.GetStartProtocol(race).Entries, entry => entry.Participant == "Новий Ігор").Time);
    }

    [Fact]
    public void ManualPreviewReportsCapacityAndDrawCannotWrapIntoTheNextDay()
    {
        var (store, race) = CreateCompetition();
        var initial = store.GetStartProtocol(race);
        var group = initial.Entries.First(entry => entry.Group == "В").GroupId;
        var draft = StartDraw.Generate(initial, [group], new TimeOnly(10, 0), 120, null, 1, new Random(13));

        Assert.Equal(["10:00 — стартують 2, ліміт 1."], StartDraw.FindConflicts(initial, draft, 1));
        store.SaveStartProtocol(initial, [group], draft, 1);
        Assert.Throws<RegistrationException>(() => StartDraw.Generate(initial, [group], new TimeOnly(23, 59), 120, 60, 2, new Random(13)));
        Assert.Equal(3, store.GetStartProtocol(race).Entries.Count(entry => entry.Time.HasValue));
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
            var groups = automatic.FindControl<ItemsControl>("AutomaticGroups")!;
            await FlushUi();
            var insertionLine = automatic.FindControl<Border>("GroupInsertionLine")!;
            var source = DrawGroupHandle(groups, "Б");
            var target = DrawGroupHandle(groups, "А");
            var from = source.TranslatePoint(new Rect(source.Bounds.Size).Center, automatic)!.Value;
            var to = target.TranslatePoint(new Point(target.Bounds.Width / 2, 2), automatic)!.Value;
            automatic.MouseDown(from, MouseButton.Left);
            automatic.MouseMove(to, RawInputModifiers.LeftMouseButton);
            Assert.True(insertionLine.IsVisible);
            automatic.MouseUp(to, MouseButton.Left);
            Assert.False(insertionLine.IsVisible);

            var savedGroups = groups.Items.Cast<StartDrawGroup>().ToArray();
            Assert.Equal(["Б", "А", "В", "Раніше"], savedGroups.Select(group => group.Name));
            await FlushUi();
            ToggleDrawGroup(automatic, groups, "А");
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
            var reopenedGroups = reopened.FindControl<ItemsControl>("AutomaticGroups")!;
            Assert.Equal(["Б", "А", "В", "Раніше", "Нова група"], reopenedGroups.Items.Cast<StartDrawGroup>().Select(group => group.Name));
            await FlushUi();
            Assert.True(DrawGroupHandle(reopenedGroups, "Б").Focus());
            reopened.KeyPress(Key.Down, RawInputModifiers.Alt, PhysicalKey.ArrowDown, null);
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
    public async Task DraggingAGroupScrollsTheListAndKeepsItsCheckmark()
    {
        var (store, race) = CreateCompetition();
        var course = store.GetCourses(race).First();
        for (var number = 1; number <= 8; number++)
        {
            var name = $"Група {number}";
            store.AddClass(race, name, course.Id);
            store.AddParticipants(race, [new ParticipantRow { FamilyName = "Новий", GivenName = "Учасник", ClassName = name }]);
        }

        var dialog = new StartDrawDialog(store, store.GetCompetitions().Single(), automatic: true);
        dialog.Show();
        try
        {
            await FlushUi();
            var groups = dialog.FindControl<ItemsControl>("AutomaticGroups")!;
            var scroll = dialog.FindControl<ScrollViewer>("GroupScroll")!;
            var dropArea = dialog.FindControl<Grid>("GroupDropArea")!;
            var line = dialog.FindControl<Border>("GroupInsertionLine")!;
            var original = groups.Items.Cast<StartDrawGroup>().ToArray();
            ToggleDrawGroup(dialog, groups, original[0].Name);
            var handle = DrawGroupHandle(groups, original[0].Name);
            var row = handle.FindAncestorOfType<Border>()!;
            var from = handle.TranslatePoint(new Rect(handle.Bounds.Size).Center, dialog)!.Value;
            var edge = dropArea.TranslatePoint(new Point(dropArea.Bounds.Width / 2, dropArea.Bounds.Height - 2), dialog)!.Value;

            dialog.MouseDown(from, MouseButton.Left);
            dialog.MouseMove(edge, RawInputModifiers.LeftMouseButton);
            Assert.True(line.IsVisible);
            Assert.Contains("dragging", row.Classes);
            Assert.Same(handle.Cursor, dropArea.Cursor);
            dialog.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            dialog.MouseUp(edge, MouseButton.Left);
            Assert.True(dialog.IsVisible);
            Assert.False(line.IsVisible);
            Assert.DoesNotContain("dragging", row.Classes);
            Assert.Null(dropArea.Cursor);
            Assert.Equal(original, groups.Items.Cast<StartDrawGroup>());

            dialog.MouseDown(from, MouseButton.Left);
            dialog.MouseMove(edge, RawInputModifiers.LeftMouseButton);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            while (scroll.Offset.Y < scroll.Extent.Height - scroll.Viewport.Height - 1)
                await Task.Delay(30, deadline.Token);
            Assert.True(scroll.Offset.Y > 0);
            dialog.MouseUp(edge, MouseButton.Left);

            var reordered = groups.Items.Cast<StartDrawGroup>().ToArray();
            Assert.Equal(original[0], reordered[^1]);
            Assert.Equal(original.Skip(1), reordered.SkipLast(1));
            Assert.Same(original[0], Assert.Single(reordered, group => group.IsSelected));
            Assert.False(line.IsVisible);
            Assert.DoesNotContain("dragging", row.Classes);
            Assert.Empty(store.GetStartProtocol(race).GroupPriority);
        }
        finally
        {
            dialog.Close();
        }
    }

    [AvaloniaFact]
    public async Task StartProtocolExportOffersAllFormatsForTheSavedProtocolDespiteFilters()
    {
        var (store, _) = CreateCompetition();
        var window = new MainWindow(store);
        window.Show();
        try
        {
            Click(window, "StartProtocolNav");
            window.FindControl<TextBox>("StartProtocolSearch")!.Text = "Коваль";
            await FlushUi();
            Click(window, "ExportStartProtocolButton");
            var dialog = Assert.Single(window.OwnedWindows.OfType<StartProtocolExportDialog>());
            Assert.Equal("Учасників: 6 · Без стартового часу: 5", dialog.FindControl<TextBlock>("Summary")!.Text);
            await FlushUi();
            var previews = dialog.GetVisualDescendants().OfType<Button>()
                .Select(button => button.CommandParameter).OfType<StartProtocolFormat>().ToArray();
            Assert.Equal(Enum.GetValues<StartProtocolFormat>(), previews);

            var save = dialog.FindControl<Button>("SaveButton")!;
            Assert.True(save.IsEnabled);
            foreach (var name in new[] { "MinuteProtocol", "GroupProtocol", "ClubProtocol" })
                dialog.FindControl<CheckBox>(name)!.IsChecked = false;
            Assert.False(save.IsEnabled);
            dialog.FindControl<CheckBox>("ClubProtocol")!.IsChecked = true;
            Assert.True(save.IsEnabled);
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
            var autoGroups = automatic.FindControl<ItemsControl>("AutomaticGroups")!;
            var autoPreview = automatic.FindControl<DataGrid>("Preview")!;
            var autoApply = automatic.FindControl<Button>("ApplyButton")!;
            var count = automatic.FindControl<TextBlock>("SelectedGroupCount")!;
            var generate = automatic.FindControl<Button>("GenerateButton")!;
            var toggleAll = automatic.FindControl<CheckBox>("ToggleAllGroups")!;
            Assert.True(generate.IsVisible);
            Assert.False(generate.IsEnabled);
            Assert.Null(generate.FindAncestorOfType<ScrollViewer>());
            Assert.Equal("Вибрано 0 з 4", count.Text);
            Click(automatic, "ToggleAllGroups");
            Assert.All(autoGroups.Items.Cast<StartDrawGroup>(), group => Assert.True(group.IsSelected));
            Assert.True(toggleAll.IsChecked);
            Assert.Equal("Вибрано 4 з 4", count.Text);
            Click(automatic, "GenerateButton");
            Assert.Equal(6, autoPreview.ItemsSource!.Cast<StartPreviewRow>().Count());
            Assert.True(autoApply.IsEnabled);
            Click(automatic, "ToggleAllGroups");
            Assert.All(autoGroups.Items.Cast<StartDrawGroup>(), group => Assert.False(group.IsSelected));
            Assert.False(toggleAll.IsChecked);
            Assert.Equal("Вибрано 0 з 4", count.Text);
            Assert.False(generate.IsEnabled);
            Assert.Empty(autoPreview.ItemsSource!.Cast<StartPreviewRow>());
            Assert.False(autoApply.IsEnabled);

            await FlushUi();
            ToggleDrawGroup(automatic, autoGroups, "А");
            ToggleDrawGroup(automatic, autoGroups, "Б");
            Assert.Equal("Вибрано 2 з 4", count.Text);
            Assert.Null(toggleAll.IsChecked);
            var compact = automatic.FindControl<CheckBox>("CompactStart")!;
            Assert.False(compact.IsChecked);
            compact.IsChecked = true;
            Assert.True(DrawGroupCheckBox(autoGroups, "Б").Focus());
            for (var move = 0; move < 2; move++)
            {
                automatic.KeyPress(Key.Up, RawInputModifiers.Alt, PhysicalKey.ArrowUp, null);
                await FlushUi();
            }
            Assert.Equal("Б", autoGroups.Items.Cast<StartDrawGroup>().First().Name);
            Assert.Equal(["А", "Б"], autoGroups.Items.Cast<StartDrawGroup>().Where(group => group.IsSelected).Select(group => group.Name).Order());
            Assert.Equal("Вибрано 2 з 4", count.Text);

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
            Assert.False(manual.FindControl<Border>("AutomaticGroupsPanel")!.IsVisible);
            var manualGroups = manual.FindControl<ListBox>("Groups")!;
            manualGroups.SelectedItem = Assert.Single(manualGroups.ItemsSource!.Cast<StartDrawGroup>(), group => group.Name == "А");
            Click(manual, "GenerateButton");
            var preview = manual.FindControl<DataGrid>("Preview")!;
            var apply = manual.FindControl<Button>("ApplyButton")!;
            Assert.True(apply.IsEnabled);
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

    private static void ToggleDrawGroup(Window dialog, ItemsControl groups, string groupName)
    {
        var checkBox = DrawGroupCheckBox(groups, groupName);
        var point = checkBox.TranslatePoint(new Rect(checkBox.Bounds.Size).Center, dialog)!.Value;
        dialog.MouseDown(point, MouseButton.Left);
        dialog.MouseUp(point, MouseButton.Left);
    }

    private static CheckBox DrawGroupCheckBox(ItemsControl groups, string groupName) =>
        Assert.Single(groups.GetVisualDescendants().OfType<CheckBox>(),
            control => control.Name == "DrawGroupCheckBox" && control.DataContext is StartDrawGroup group && group.Name == groupName);

    private static Border DrawGroupHandle(ItemsControl groups, string groupName) =>
        Assert.Single(groups.GetVisualDescendants().OfType<Border>(),
            control => control.Name == "GroupDragHandle" && control.DataContext is StartDrawGroup group && group.Name == groupName);

    private static async Task FlushUi() => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

    public void Dispose() => _directory.Delete(recursive: true);
}
