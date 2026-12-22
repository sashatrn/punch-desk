using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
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
            Assert.Single(saved.ItemsSource!.Cast<StartProtocolEntry>());

            Click(window, "AutomaticStartDrawButton");
            var automatic = Assert.Single(window.OwnedWindows.OfType<StartDrawDialog>());
            var autoGroups = automatic.FindControl<ListBox>("Groups")!;
            foreach (var group in autoGroups.ItemsSource!.Cast<StartDrawGroup>().Where(group => group.Name is "А" or "Б"))
                autoGroups.SelectedItems!.Add(group);
            Click(automatic, "GenerateButton");
            Assert.Equal(3, automatic.FindControl<DataGrid>("Preview")!.ItemsSource!.Cast<StartPreviewRow>().Count());
            Assert.True(automatic.FindControl<Button>("ApplyButton")!.IsEnabled);
            Click(automatic, "CancelButton");
            await FlushUi();
            Assert.Single(store.GetStartProtocol(race).Entries, entry => entry.Time.HasValue);

            Click(window, "ManualStartDrawButton");
            var manual = Assert.Single(window.OwnedWindows.OfType<StartDrawDialog>());
            await FlushUi();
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
            Assert.Equal(3, saved.ItemsSource!.Cast<StartProtocolEntry>().Count());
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

    private static async Task FlushUi() => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

    public void Dispose() => _directory.Delete(recursive: true);
}
