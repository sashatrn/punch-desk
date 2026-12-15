using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using PunchDesk;
using PunchDesk.Data;
using PunchDesk.Tests;
using PunchDesk.Views;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(TestAppBuilder))]

namespace PunchDesk.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
}

public sealed class RegistrationTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("punchdesk-test-");

    private string DatabasePath => Path.Combine(_directory.FullName, "test.db");

    [AvaloniaFact]
    public async Task RegistrationThroughTheAppImportsExcelAndPersistsGridEdits()
    {
        var store = new EventStore(DatabasePath);
        var window = new MainWindow(store);
        window.Show();
        try
        {
            Click(window, "Нове змагання");
            var competitionDialog = Assert.Single(window.OwnedWindows.OfType<CompetitionDialog>());
            Field<TextBox>(competitionDialog, "NameInput").Text = "Тестовий старт";
            Click(competitionDialog, "Створити");
            await FlushUi();
            var competition = Assert.Single(store.GetCompetitions());

            Field<TextBox>(window, "CourseName").Text = "Середня";
            Field<TextBox>(window, "ControlCodes").Text = "31, 42  56";
            Click(window, "Додати дистанцію");
            Field<TextBox>(window, "ClassName").Text = "Ж21";
            Click(window, "Додати групу");
            Assert.Equal("31 42 56", Assert.Single(store.GetCourses(competition.Id)).Controls);
            Assert.Equal("Середня", Assert.Single(store.GetClasses(competition.Id)).CourseName);

            Field<TabControl>(window, "Workspace").SelectedItem = Field<TabItem>(window, "ParticipantsTab");
            Click(window, "Додати учасника");
            var manual = Assert.Single(window.OwnedWindows.OfType<ParticipantDialog>());
            Field<TextBox>(manual, "FamilyInput").Text = "Шевченко";
            Field<TextBox>(manual, "GivenInput").Text = "Ірина";
            Click(manual, "Додати");
            await FlushUi();

            await window.Clipboard!.SetTextAsync("Група\tЧип\tПрізвище\tІм’я\tКлуб\r\n" +
                "Ж21\t8123456\tКоваль\tМарія\t\"Клуб\tПівніч\"\r\n" +
                "Ж21\t\tЛис\tОлена\t\r\n");
            Field<Button>(window, "PasteButton").Focus();
            var pasteModifier = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
            window.KeyPress(Key.V, pasteModifier, default, "v");
            await FlushUi();
            var preview = Assert.Single(window.OwnedWindows.OfType<ImportDialog>());
            Click(preview, "Додати учасників");
            await FlushUi();

            var grid = Field<DataGrid>(window, "ParticipantsGrid");
            var rows = Assert.IsAssignableFrom<IEnumerable<ParticipantRow>>(grid.ItemsSource).ToArray();
            Assert.Equal(3, rows.Length);
            Assert.Equal("Клуб\tПівніч", rows[1].Club);
            Assert.Equal("", rows[2].Chip);

            grid.SelectedIndex = 0;
            grid.CurrentColumn = grid.Columns[4];
            Assert.True(grid.BeginEdit());
            await FlushUi();
            Assert.Single(grid.GetVisualDescendants().OfType<TextBox>()).Text = "7654321";
            Assert.True(grid.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true));
            await FlushUi();

            var reopened = new EventStore(DatabasePath).GetParticipants(competition.Id);
            Assert.Equal(3, reopened.Count);
            Assert.Equal("7654321", reopened[0].Chip);
            Assert.Equal("8123456", reopened[1].Chip);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void BulkRegistrationRejectsUnknownGroupsAndDuplicateChipsWithoutSavingAPartialBatch()
    {
        var store = new EventStore(DatabasePath);
        var race = store.AddCompetition("Тренування", new DateOnly(2026, 12, 14));
        store.AddCourse(race, "Легка", "31 42 31");
        store.AddClass(race, "Ж21", Assert.Single(store.GetCourses(race)).Id);
        store.AddParticipants(race, [Row("Ж21", "27")]);

        ParticipantRow[] rows = [Row("Ж21", "31"), Row("Інша", "031"), Row("Ж21", "027"), Row("Ж21", "")];
        Assert.Throws<RegistrationException>(() => store.AddParticipants(race, rows));
        Assert.Contains("повторюється", rows[0].Error);
        Assert.Contains("групу", rows[1].Error);
        Assert.Contains("уже призначено", rows[2].Error);
        Assert.Empty(rows[3].Error);
        Assert.Single(store.GetParticipants(race));

        rows[1].ClassName = "ж21";
        rows[1].Chip = "32";
        rows[2].Chip = "";
        store.AddParticipants(race, rows);
        Assert.Equal(5, store.GetParticipants(race).Count);
    }

    [AvaloniaFact]
    public async Task ChangingAnExcelColumnMappingPreservesCorrectionsToOtherColumns()
    {
        var store = new EventStore(DatabasePath);
        var race = CreateRace(store, "Перший старт");
        var window = new MainWindow(store);
        window.Show();
        try
        {
            await window.Clipboard!.SetTextAsync("Прізвище\tІм’я\tГрупа\tКлуб\tКоманда\nЛис\tОлена\tПомилка\tПівніч\tПівдень");
            Click(window, "Вставити з Excel…");
            await FlushUi();
            var dialog = Assert.Single(window.OwnedWindows.OfType<ImportDialog>());
            var preview = Field<DataGrid>(dialog, "Preview");
            preview.SelectedIndex = 0;
            preview.CurrentColumn = preview.Columns[2];
            Assert.True(preview.BeginEdit());
            await FlushUi();
            Assert.Single(preview.GetVisualDescendants().OfType<TextBox>()).Text = "Ж21";
            Assert.True(preview.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true));
            Field<ComboBox>(dialog, "ClubSource").SelectedIndex = 5;

            Assert.True(Field<Button>(dialog, "ImportButton").IsEnabled);
            Click(dialog, "Додати учасників");
            await FlushUi();
            var saved = Assert.Single(store.GetParticipants(race));
            Assert.Equal("Ж21", saved.ClassName);
            Assert.Equal("Південь", saved.Club);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void SwitchingCompetitionsClearsSetupInputs()
    {
        var store = new EventStore(DatabasePath);
        CreateRace(store, "Перший старт");
        var secondRace = CreateRace(store, "Другий старт");
        var window = new MainWindow(store);
        window.Show();
        try
        {
            Field<TextBox>(window, "CourseName").Text = "Чернетка дистанції";
            Field<TextBox>(window, "ControlCodes").Text = "31 42";
            Field<TextBox>(window, "ClassName").Text = "Чернетка групи";
            Field<ListBox>(window, "CompetitionList").SelectedItem =
                store.GetCompetitions().Single(race => race.Id != secondRace);

            Assert.True(string.IsNullOrEmpty(Field<TextBox>(window, "CourseName").Text));
            Assert.True(string.IsNullOrEmpty(Field<TextBox>(window, "ControlCodes").Text));
            Assert.True(string.IsNullOrEmpty(Field<TextBox>(window, "ClassName").Text));
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void ClearedParticipantFieldsAreValidatedAndOptionalFieldsCanBeSavedEmpty()
    {
        var store = new EventStore(DatabasePath);
        var race = CreateRace(store, "Тренування");
        var row = Row(null, null);
        row.Club = null;

        var error = Assert.Throws<RegistrationException>(() => store.AddParticipants(race, [row]));
        Assert.Contains("групу", error.Message);
        row.ClassName = "Ж21";
        store.AddParticipants(race, [row]);
        var saved = Assert.Single(store.GetParticipants(race));
        Assert.Equal("", saved.Club);
        Assert.Equal("", saved.Chip);
    }

    [AvaloniaFact]
    public async Task EditingAndCopyingCoursesAndReassigningAClassKeepsRegisteredParticipants()
    {
        var store = new EventStore(DatabasePath);
        var race = CreateRace(store, "Тестовий старт");
        var original = Assert.Single(store.GetCourses(race));
        store.AddClass(race, "Ч21", original.Id);
        var window = new MainWindow(store);
        window.Show();
        try
        {
            Click(window, "Додати учасника");
            var manual = Assert.Single(window.OwnedWindows.OfType<ParticipantDialog>());
            Field<TextBox>(manual, "FamilyInput").Text = "Лис";
            Field<TextBox>(manual, "GivenInput").Text = "Олена";
            var classInput = Field<ComboBox>(manual, "ClassInput");
            classInput.SelectedItem = Assert.IsAssignableFrom<IEnumerable<RaceClass>>(classInput.ItemsSource)
                .Single(group => group.Name == "Ж21");
            Click(manual, "Додати");
            await FlushUi();
            var participantId = Assert.Single(store.GetParticipants(race)).Id;

            var workspace = Field<TabControl>(window, "Workspace");
            workspace.SelectedItem = Field<TabItem>(window, "SetupTab");
            await FlushUi();
            Click(window, "Редагувати", (Course course) => course.Id == original.Id);
            var courseDialog = Assert.Single(window.OwnedWindows.OfType<CourseDialog>());
            var groups = Field<TextBlock>(courseDialog, "Groups").Text!;
            Assert.Contains("Ж21", groups);
            Assert.Contains("Ч21", groups);
            Field<TextBox>(courseDialog, "NameInput").Text = "Оновлена";
            Field<TextBox>(courseDialog, "ControlsInput").Text = "31, 42 31";
            Click(courseDialog, "Зберегти");
            await FlushUi();
            var updated = Assert.Single(store.GetCourses(race));
            Assert.Equal(new Course(original.Id, "Оновлена", "31 42 31"), updated);

            Click(window, "Створити копію", (Course course) => course.Id == original.Id);
            var copyDialog = Assert.Single(window.OwnedWindows.OfType<CourseDialog>());
            Assert.Equal("Оновлена (копія)", Field<TextBox>(copyDialog, "NameInput").Text);
            Assert.Equal(updated.Controls, Field<TextBox>(copyDialog, "ControlsInput").Text);
            Field<TextBox>(copyDialog, "ControlsInput").Text = "31 56";
            Click(copyDialog, "Створити копію");
            await FlushUi();
            var copy = store.GetCourses(race).Single(course => course.Id != original.Id);
            Assert.Equal("31 56", copy.Controls);
            Assert.All(store.GetClasses(race), group => Assert.Equal(original.Id, group.CourseId));

            Click(window, "Редагувати", (RaceClass group) => group.Name == "Ж21");
            var classDialog = Assert.Single(window.OwnedWindows.OfType<RaceClassDialog>());
            var courses = Field<ComboBox>(classDialog, "CourseInput");
            Assert.Equal(original.Id, Assert.IsType<Course>(courses.SelectedItem).Id);
            courses.SelectedItem = Assert.IsAssignableFrom<IEnumerable<Course>>(courses.ItemsSource)
                .Single(course => course.Id == copy.Id);
            var impact = Field<TextBlock>(classDialog, "Impact");
            Assert.True(impact.IsVisible);
            Assert.Contains("Учасників: 1", impact.Text);
            Field<TextBox>(classDialog, "NameInput").Text = "Ж20";
            Click(classDialog, "Зберегти");
            await FlushUi();

            var reloaded = new EventStore(DatabasePath);
            var classes = reloaded.GetClasses(race);
            Assert.Equal(copy.Id, classes.Single(group => group.Name == "Ж20").CourseId);
            Assert.Equal(original.Id, classes.Single(group => group.Name == "Ч21").CourseId);
            var participant = Assert.Single(reloaded.GetParticipants(race));
            Assert.Equal(participantId, participant.Id);
            Assert.Equal("Ж20", participant.ClassName);
            workspace.SelectedItem = Field<TabItem>(window, "ParticipantsTab");
            var grid = Field<DataGrid>(window, "ParticipantsGrid");
            Assert.Equal("Ж20", Assert.Single(Assert.IsAssignableFrom<IEnumerable<ParticipantRow>>(grid.ItemsSource)).ClassName);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void EditingSetupRejectsDuplicatesInvalidControlsAndCrossCompetitionReferences()
    {
        var store = new EventStore(DatabasePath);
        var race = CreateRace(store, "Перший старт");
        var otherRace = CreateRace(store, "Другий старт");
        var course = Assert.Single(store.GetCourses(race));
        var group = Assert.Single(store.GetClasses(race));
        var otherCourse = Assert.Single(store.GetCourses(otherRace));
        store.AddCourse(race, "Середня", "31 56");
        store.AddClass(race, "Ж20", course.Id);

        Assert.Throws<RegistrationException>(() => store.UpdateCourse(race, course.Id, "середня", "32 42"));
        Assert.Throws<RegistrationException>(() => store.UpdateCourse(race, course.Id, "Нова", "31 0"));
        Assert.Throws<RegistrationException>(() => store.UpdateCourse(race, otherCourse.Id, "Нова", "31 42"));
        Assert.Throws<RegistrationException>(() => store.UpdateClass(race, group.Id, "ж20", course.Id));
        Assert.Throws<RegistrationException>(() => store.UpdateClass(race, group.Id, "Ж21", otherCourse.Id));

        Assert.Equal(course, store.GetCourses(race).Single(saved => saved.Id == course.Id));
        Assert.Equal(group, store.GetClasses(race).Single(saved => saved.Id == group.Id));
        Assert.Equal(otherCourse, Assert.Single(store.GetCourses(otherRace)));
    }

    private static long CreateRace(EventStore store, string name)
    {
        var race = store.AddCompetition(name, new DateOnly(2026, 12, 14));
        store.AddCourse(race, "Легка", "31 42");
        store.AddClass(race, "Ж21", Assert.Single(store.GetCourses(race)).Id);
        return race;
    }

    private static ParticipantRow Row(string? group, string? chip) =>
        new() { FamilyName = "Тест", GivenName = "Учасник", ClassName = group, Chip = chip };

    private static T Field<T>(Window window, string name) where T : Control => window.FindControl<T>(name)!;

    private static void Click(Window window, string label) => Assert.Single(window.GetVisualDescendants().OfType<Button>(),
        button => Equals(button.Content, label)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Click<T>(Window window, string label, Func<T, bool> matches) =>
        Assert.Single(window.GetVisualDescendants().OfType<Button>(),
            button => Equals(button.Content, label) && button.DataContext is T item && matches(item))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task FlushUi() => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _directory.Delete(recursive: true);
    }
}
