using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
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
    public async Task TextInputsAndDropdownsAreCompactWhileButtonsUseTheThemeHeight()
    {
        var store = new EventStore(DatabasePath);
        CreateRace(store, "Змагання");
        var window = new MainWindow(store);
        window.Show();
        try
        {
            await FlushUi();
            AssertCompactInput(Field<TextBox>(window, "ParticipantSearch"), Field<Button>(window, "AddParticipantButton"));
            Assert.True(double.IsNaN(Field<CheckBox>(window, "WithoutChip").Height));
            Assert.True(double.IsNaN(Field<ToggleButton>(window, "ParticipantReadoutToggle").Height));
            Assert.Equal(40, Field<Button>(window, "ParticipantsNav").MinHeight);

            ClickField(window, "AddParticipantButton");
            var participant = Assert.Single(window.OwnedWindows.OfType<ParticipantDialog>());
            await FlushUi();
            AssertCompactInput(Field<TextBox>(participant, "ChipInput"), Field<Button>(participant, "ScanChipButton"));
            Assert.Equal(32, Field<ComboBox>(participant, "ClassInput").Bounds.Height, precision: 2);
            var cancel = Assert.Single(participant.GetVisualDescendants().OfType<Button>(), button => button.IsCancel);
            var save = Field<Button>(participant, "SaveParticipantButton");
            Assert.True(double.IsNaN(save.Height));
            Assert.True(double.IsNaN(cancel.Height));
            Assert.Equal(cancel.Bounds.Height, save.Bounds.Height, precision: 2);
            await ClickControl(participant, cancel);

            ClickField(window, "SettingsNav");
            await FlushUi();
            AssertCompactInput(Field<ComboBox>(window, "ReaderPort"), Field<Button>(window, "RefreshReaderPorts"));

            ClickField(window, "CoursesNav");
            await FlushUi();
            AssertToolbarAboveGrid(window, "CoursesGrid", "ImportCoursesButton", "EditCourseButton", "CopyCourseButton",
                "DeleteCourseButton", "AddCourseButton");
            ClickField(window, "ClassesNav");
            await FlushUi();
            AssertToolbarAboveGrid(window, "ClassesGrid", "EditClassButton", "CopyClassButton", "DeleteClassButton", "AddClassButton");
        }
        finally
        {
            window.Close();
        }

        static void AssertCompactInput(Control input, Button button)
        {
            Assert.Equal(32, input.Bounds.Height, precision: 2);
            Assert.True(double.IsNaN(button.Height));
            Assert.InRange(Math.Abs(input.Bounds.Center.Y - button.Bounds.Center.Y), 0, 1);
        }

        static void AssertToolbarAboveGrid(Window window, string table, params string[] actions)
        {
            var grid = Field<DataGrid>(window, table);
            Assert.True(grid.IsReadOnly);
            var gridTop = grid.TranslatePoint(default, window)!.Value.Y;
            foreach (var action in actions)
            {
                var button = Field<Button>(window, action);
                Assert.True(button.IsVisible);
                Assert.True(button.Focusable);
                Assert.True(button.TranslatePoint(default, window)!.Value.Y + button.Bounds.Height <= gridTop);
            }
        }
    }

    [AvaloniaFact]
    public async Task RegistrationThroughTheAppImportsExcelAndPersistsGridEdits()
    {
        var store = new EventStore(DatabasePath);
        var window = new MainWindow(store);
        window.Show();
        try
        {
            if (NativeMenu.GetMenu(window) is { } nativeMenu)
            {
                var competitionMenu = Assert.Single(nativeMenu.Items.OfType<NativeMenuItem>(), item => item.Header == "Змагання");
                var recentMenu = Assert.Single(competitionMenu.Menu!.Items.OfType<NativeMenuItem>(), item => item.Header == "Недавні");
                Assert.False(recentMenu.IsEnabled);
                Assert.Null(recentMenu.Menu);
            }

            Click(window, "Створити змагання");
            var competitionDialog = Assert.Single(window.OwnedWindows.OfType<CompetitionDialog>());
            Field<TextBox>(competitionDialog, "NameInput").Text = "Тестовий старт";
            Click(competitionDialog, "Створити");
            await FlushUi();
            var competition = Assert.Single(store.GetCompetitions());
            Assert.Equal(competition.Date, Assert.Single(store.GetStages(competition.Id)).Date);
            Assert.Empty(window.OwnedWindows);
            Assert.Equal("Тестовий старт — Відмітка", window.Title);
            Assert.True(Field<Grid>(window, "CoursesPage").IsVisible);

            ClickField(window, "AddCourseButton");
            var course = Assert.Single(window.OwnedWindows.OfType<CourseDialog>());
            Field<TextBox>(course, "NameInput").Text = "Середня";
            Field<TextBox>(course, "ControlsInput").Text = "31, 42  56";
            ClickField(course, "SaveButton");
            await FlushUi();
            Assert.Equal("31 42 56", Field<SelectableTextBlock>(window, "SelectedCourseControls").Text);

            ClickField(window, "ClassesNav");
            ClickField(window, "AddClassButton");
            var group = Assert.Single(window.OwnedWindows.OfType<RaceClassDialog>());
            Field<TextBox>(group, "NameInput").Text = "Ж21";
            ClickField(group, "SaveButton");
            await FlushUi();
            Assert.Equal("31 42 56", Assert.Single(store.GetCourses(competition.Id)).Controls);
            Assert.Equal("Середня", Assert.Single(store.GetClasses(competition.Id)).CourseName);

            ClickField(window, "ParticipantsNav");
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
            grid.CurrentColumn = Column(grid, "chip");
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

    [AvaloniaFact]
    public async Task InvalidTypedCompetitionDateCannotSaveThePreviousSelection()
    {
        var store = new EventStore(DatabasePath);
        var window = new MainWindow(store);
        window.Show();
        try
        {
            Click(window, "Створити змагання");
            var dialog = Assert.Single(window.OwnedWindows.OfType<CompetitionDialog>());
            await FlushUi();

            Field<TextBox>(dialog, "NameInput").Text = "Тестовий старт";
            var picker = Field<CalendarDatePicker>(dialog, "DateInput");
            Assert.Equal(DateTime.Today, picker.SelectedDate);
            Assert.Equal(DayOfWeek.Monday, picker.FirstDayOfWeek);
            var textBox = Assert.Single(picker.GetVisualDescendants().OfType<TextBox>());
            Assert.Equal(34, picker.MinHeight);
            Assert.Equal(32, Field<TextBox>(dialog, "NameInput").Bounds.Height, precision: 2);
            var calendarButton = Assert.Single(picker.GetVisualDescendants().OfType<Button>(), button => button.Name == "PART_Button");
            var calendarButtonTop = calendarButton.TranslatePoint(new Point(0, 0), picker)!.Value.Y;
            Assert.InRange(calendarButtonTop, 0, picker.Bounds.Height - calendarButton.Bounds.Height);
            var createButton = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button => button.IsDefault);
            var createPoint = createButton.TranslatePoint(new Rect(createButton.Bounds.Size).Center, dialog)!.Value;

            Assert.True(textBox.Focus());
            textBox.Text = "30.02.2028";
            dialog.MouseDown(createPoint, MouseButton.Left);
            await FlushUi();
            dialog.MouseUp(createPoint, MouseButton.Left);

            Assert.Contains("error", Field<TextBlock>(dialog, "DateHint").Classes);
            Assert.Empty(store.GetCompetitions());

            Assert.True(textBox.Focus());
            textBox.Text = "29.02.2028";
            dialog.MouseDown(createPoint, MouseButton.Left);
            await FlushUi();
            Assert.Equal(new DateTime(2028, 2, 29), picker.SelectedDate);
            dialog.MouseUp(createPoint, MouseButton.Left);
            await FlushUi();

            Assert.Equal(new DateOnly(2028, 2, 29), Assert.Single(store.GetCompetitions()).Date);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task IndividualStartNumberIsOptionalEditableAndAvailableInTheStartProtocol()
    {
        var store = new EventStore(DatabasePath);
        var race = CreateRace(store, "Змагання");
        using (var connection = new SqliteConnection($"Data Source={DatabasePath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE participants DROP COLUMN start_number";
            command.ExecuteNonQuery();
        }
        store = new EventStore(DatabasePath);
        var window = new MainWindow(store);
        window.Show();
        try
        {
            var grid = Field<DataGrid>(window, "ParticipantsGrid");
            Assert.True(Column(grid, "start-number").IsVisible);
            ClickField(window, "AddParticipantButton");
            var dialog = Assert.Single(window.OwnedWindows.OfType<ParticipantDialog>());
            Field<TextBox>(dialog, "FamilyInput").Text = "Коваль";
            Field<TextBox>(dialog, "GivenInput").Text = "Ірина";
            var input = Field<TextBox>(dialog, "StartNumberInput");
            Assert.True(input.IsVisible);
            input.Text = "0";
            ClickField(dialog, "SaveParticipantButton");
            Assert.Contains("цілим додатним", Field<TextBlock>(dialog, "Error").Text);
            Assert.Empty(store.GetParticipants(race));

            input.Text = " 19 ";
            ClickField(dialog, "SaveParticipantButton");
            await FlushUi();
            var reopened = new EventStore(DatabasePath);
            Assert.Equal("19", Assert.Single(reopened.GetParticipants(race)).StartNumber);
            Assert.Equal(19, Assert.Single(reopened.GetStartProtocol(race).Entries).StartNumber);

            grid.SelectedIndex = 0;
            ClickField(window, "EditParticipantButton");
            var editor = Assert.Single(window.OwnedWindows.OfType<ParticipantDialog>());
            var number = Field<TextBox>(editor, "StartNumberInput");
            Assert.Equal("19", number.Text);
            number.Clear();
            ClickField(editor, "SaveParticipantButton");
            await FlushUi();
            Assert.Null(Assert.Single(reopened.GetStartProtocol(race).Entries).StartNumber);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void TeamRogaineUsesTheTeamNumberAndOffersNoIndividualStartNumber()
    {
        var store = new EventStore(DatabasePath);
        var race = store.AddCompetition("Командне", new DateOnly(2027, 4, 17), CompetitionFormat.TeamRogaine);
        store.AddClass(race, "Ж21", store.AddCourse(race, "Дистанція", "31"));
        var row = Row("Ж21", "");
        row.StartNumber = "42";
        Assert.Contains("призначається команді", Assert.Throws<RegistrationException>(() => store.AddParticipants(race, [row])).Message);

        var window = new MainWindow(store);
        window.Show();
        try
        {
            Assert.False(Column(Field<DataGrid>(window, "ParticipantsGrid"), "start-number").IsVisible);
            ClickField(window, "AddParticipantButton");
            var dialog = Assert.Single(window.OwnedWindows.OfType<ParticipantDialog>());
            Assert.False(Field<TextBox>(dialog, "StartNumberInput").IsVisible);
            Click(dialog, "Скасувати");
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void StartNumbersAreUniqueAcrossGroupsWithinACompetition()
    {
        var store = new EventStore(DatabasePath);
        var race = CreateRace(store, "Перший старт");
        store.AddClass(race, "Ч21", Assert.Single(store.GetCourses(race)).Id);
        var otherRace = CreateRace(store, "Другий старт");
        var row = Row("Ж21", "");
        row.StartNumber = "25";
        store.AddParticipants(race, [row]);
        store.AddParticipants(otherRace, [row]);

        var other = Row("Ч21", "");
        other.StartNumber = "025";
        Assert.Contains("25 уже призначено", Assert.Throws<RegistrationException>(() => store.AddParticipants(race, [other])).Message);
        other.StartNumber = "26";
        store.AddParticipants(race, [other]);

        var existing = Assert.Single(store.GetParticipants(race), participant => participant.ClassName == "Ж21");
        store.UpdateParticipant(race, existing);
        existing.StartNumber = "26";
        Assert.Contains("26 уже призначено", Assert.Throws<RegistrationException>(() => store.UpdateParticipant(race, existing)).Message);
        Assert.Equal("25", Assert.Single(store.GetParticipants(race), participant => participant.Id == existing.Id).StartNumber);
    }

    [AvaloniaFact]
    public async Task CalendarSelectionReplacesAnInvalidTypedCompetitionDate()
    {
        var store = new EventStore(DatabasePath);
        var window = new MainWindow(store);
        window.Show();
        try
        {
            Click(window, "Створити змагання");
            var dialog = Assert.Single(window.OwnedWindows.OfType<CompetitionDialog>());
            await FlushUi();
            Field<TextBox>(dialog, "NameInput").Text = "Тестовий старт";
            var picker = Field<CalendarDatePicker>(dialog, "DateInput");
            var textBox = Assert.Single(picker.GetVisualDescendants().OfType<TextBox>());
            Assert.True(textBox.Focus());
            textBox.Text = "30.02.2028";
            var calendarButton = Assert.Single(picker.GetVisualDescendants().OfType<Button>(), button => button.Name == "PART_Button");
            calendarButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await FlushUi();
            Assert.True(picker.IsDropDownOpen);

            var calendar = Assert.Single(dialog.GetVisualDescendants().OfType<Calendar>());
            var selectedDate = DateTime.Today.AddDays(DateTime.Today.Day == 1 ? 1 : -1);
            var day = Assert.Single(calendar.GetVisualDescendants().OfType<CalendarDayButton>(),
                button => Equals(button.DataContext, selectedDate));
            var dayPoint = day.TranslatePoint(new Rect(day.Bounds.Size).Center, dialog)!.Value;
            dialog.MouseDown(dayPoint, MouseButton.Left);
            dialog.MouseUp(dayPoint, MouseButton.Left);
            await FlushUi();

            Assert.False(picker.IsDropDownOpen);
            Click(dialog, "Створити");
            await FlushUi();
            Assert.Equal(DateOnly.FromDateTime(selectedDate), Assert.Single(store.GetCompetitions()).Date);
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
            preview.CurrentColumn = Column(preview, "group");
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
    public async Task SwitchingCompetitionsClearsSetupTableSelections()
    {
        var store = new EventStore(DatabasePath);
        CreateRace(store, "Перший старт");
        var secondRace = CreateRace(store, "Другий старт");
        var window = new MainWindow(store);
        window.Show();
        try
        {
            Assert.Equal(!OperatingSystem.IsMacOS(), Field<Border>(window, "CompetitionMenuBar").IsVisible);
            Assert.Equal(OperatingSystem.IsMacOS(), NativeMenu.GetMenu(window) is not null);
            ClickField(window, "ClassesNav");
            await FlushUi();
            Field<DataGrid>(window, "ClassesGrid").SelectedIndex = 0;
            ClickField(window, "CoursesNav");
            await FlushUi();
            Field<DataGrid>(window, "CoursesGrid").SelectedIndex = 0;
            Assert.Equal("31 42", Field<SelectableTextBlock>(window, "SelectedCourseControls").Text);
            ClickCompetitionMenuItem(window, "Відкрити інше…");
            var picker = Assert.Single(window.OwnedWindows.OfType<CompetitionPickerDialog>());
            Field<ListBox>(picker, "CompetitionPicker").SelectedItem =
                store.GetCompetitions().Single(race => race.Id != secondRace);
            Click(picker, "Відкрити");
            await FlushUi();

            Assert.Equal("Перший старт — Відмітка", window.Title);
            Assert.Equal(["Перший старт", "Другий старт"], store.GetRecentCompetitions().Select(race => race.Name));
            Assert.Equal(-1, Field<DataGrid>(window, "CoursesGrid").SelectedIndex);
            Assert.Equal(-1, Field<DataGrid>(window, "ClassesGrid").SelectedIndex);
            Assert.Null(Field<SelectableTextBlock>(window, "SelectedCourseControls").Text);

            ClickCompetitionMenuItem(window, "Закрити змагання");
            Assert.Equal("Відмітка", window.Title);
            Assert.True(Field<Border>(window, "EmptyEvent").IsVisible);
            Assert.True(Field<Button>(window, "OpenCompetitionButton").IsEnabled);
            var recentRace = store.GetRecentCompetitions()[1];
            Assert.Equal(secondRace, recentRace.Id);
            ClickCompetitionMenuItem(window, "Недавні", $"{recentRace.Name} · {recentRace.DisplayDate}");
            Assert.Equal("Другий старт — Відмітка", window.Title);
        }
        finally
        {
            window.Close();
        }
    }

    private static void ClickCompetitionMenuItem(MainWindow window, params string[] headers)
    {
        if (NativeMenu.GetMenu(window) is { } nativeMenu)
        {
            var item = Assert.Single(nativeMenu.Items.OfType<NativeMenuItem>(), candidate => candidate.Header == "Змагання");
            foreach (var header in headers)
            {
                item = Assert.Single(item.Menu!.Items.OfType<NativeMenuItem>(), candidate => candidate.Header == header);
                Assert.True(item.IsEnabled);
            }
            ((INativeMenuItemExporterEventsImplBridge)item).RaiseClicked();
            return;
        }

        var menu = Assert.IsType<Menu>(Field<Border>(window, "CompetitionMenuBar").Child);
        var windowItem = Assert.Single(menu.Items.OfType<MenuItem>(), candidate => Equals(candidate.Header, "Змагання"));
        foreach (var header in headers)
        {
            windowItem = Assert.Single(windowItem.Items.OfType<MenuItem>(), candidate => Equals(candidate.Header, header));
            Assert.True(windowItem.IsEnabled);
        }
        windowItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    [AvaloniaFact]
    public async Task CompetitionMenuCreatesAndOpensAPopulatedTestCompetition()
    {
        var store = new EventStore(DatabasePath);
        var regularId = store.AddCompetition("Звичайне змагання", new DateOnly(2027, 1, 1));
        var window = new MainWindow(store);
        window.Show();
        try
        {
            ClickCompetitionMenuItem(window, "Створити тестове змагання…");
            var dialog = Assert.Single(window.OwnedWindows.OfType<CompetitionDialog>());
            Assert.Equal("Нове тестове змагання", dialog.Title);
            Click(dialog, "Скасувати");
            await FlushUi();
            Assert.False(Assert.Single(store.GetCompetitions()).IsTest);

            ClickCompetitionMenuItem(window, "Створити тестове змагання…");
            dialog = Assert.Single(window.OwnedWindows.OfType<CompetitionDialog>());
            Field<TextBox>(dialog, "NameInput").Text = "Перевірка реєстрації";
            var date = new DateOnly(2027, 2, 5);
            Field<CalendarDatePicker>(dialog, "DateInput").SelectedDate = date.ToDateTime(TimeOnly.MinValue);
            Click(dialog, "Створити");
            await FlushUi();

            var reopened = new EventStore(DatabasePath);
            var competition = Assert.Single(reopened.GetCompetitions(), item => item.IsTest);
            Assert.Equal("Перевірка реєстрації", competition.Name);
            Assert.Equal(date, competition.Date);
            Assert.Equal(competition, reopened.GetRecentCompetitions()[0]);
            Assert.Equal("Перевірка реєстрації (тестове) — Відмітка", window.Title);
            Assert.True(Field<Grid>(window, "ParticipantsPage").IsVisible);

            var courses = reopened.GetCourses(competition.Id);
            var groups = reopened.GetClasses(competition.Id);
            var participants = reopened.GetParticipants(competition.Id);
            Assert.Equal(3, courses.Count);
            Assert.Equal(5, groups.Count);
            Assert.Equal(100, participants.Count);
            Assert.Equal(5, participants.Select(row => row.Club).Distinct().Count());
            Assert.Equal(100, participants.Select(row => row.Chip).Distinct().Count());
            Assert.All(participants, row => Assert.True(int.TryParse(row.Chip, out var chip) && chip > 0));
            Assert.All(courses, course => Assert.Contains(groups, group => group.CourseId == course.Id));
            Assert.All(groups, group => Assert.Equal(20, participants.Count(row => row.ClassName == group.Name)));
            Assert.Empty(reopened.GetParticipants(regularId));

            ClickCompetitionMenuItem(window, "Закрити змагання");
            ClickCompetitionMenuItem(window, "Недавні", $"Перевірка реєстрації (тестове) · {competition.DisplayDate}");
            Assert.Equal("Перевірка реєстрації (тестове) — Відмітка", window.Title);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void CreatingATestCompetitionUpgradesAnExistingDatabase()
    {
        using (var connection = new SqliteConnection($"Data Source={DatabasePath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE competitions (id INTEGER PRIMARY KEY, name TEXT NOT NULL, race_date TEXT NOT NULL);
                INSERT INTO competitions VALUES (1, 'Раніше створене змагання', '2026-12-14');
                """;
            command.ExecuteNonQuery();
        }

        var store = new EventStore(DatabasePath);
        var testId = store.AddTestCompetition("Тренувальний старт", new DateOnly(2027, 1, 1));
        var competitions = new EventStore(DatabasePath).GetCompetitions();
        Assert.True(Assert.Single(competitions, item => item.Id == testId).IsTest);
        var existing = Assert.Single(competitions, item => item.Id == 1);
        Assert.False(existing.IsTest);
        Assert.Equal("Раніше створене змагання", existing.DisplayName);
    }

    [Fact]
    public void FailedTestCompetitionCreationLeavesNoPartialData()
    {
        var store = new EventStore(DatabasePath);
        using var connection = new SqliteConnection($"Data Source={DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER reject_test_chip BEFORE INSERT ON participants WHEN NEW.chip = 8000050
            BEGIN
                SELECT RAISE(ABORT, 'Test chip rejected');
            END;
            """;
        command.ExecuteNonQuery();

        Assert.Throws<SqliteException>(() => store.AddTestCompetition("Тренувальний старт", new DateOnly(2027, 1, 1)));
        Assert.Empty(store.GetCompetitions());
        command.CommandText = """
            SELECT (SELECT COUNT(*) FROM courses) + (SELECT COUNT(*) FROM race_classes) + (SELECT COUNT(*) FROM participants)
            """;
        Assert.Equal(0L, command.ExecuteScalar());
    }

    [AvaloniaFact]
    public async Task CollapsedNavigationAndTheLastCompetitionAreRestored()
    {
        var store = new EventStore(DatabasePath);
        var first = CreateRace(store, "Перший старт");
        CreateRace(store, "Другий старт");
        store.RememberCompetition(first);

        var firstWindow = new MainWindow(store);
        firstWindow.Show();
        try
        {
            AssertArrowDirection(firstWindow, 1);
            ClickField(firstWindow, "ToggleNavigation");
            ClickField(firstWindow, "CoursesNav");
            await FlushUi();
            AssertArrowDirection(firstWindow, -1);
            Assert.True(Field<Grid>(firstWindow, "CoursesPage").IsVisible);
            Assert.Contains("active", Field<Button>(firstWindow, "CoursesNav").Classes);
            Assert.False(Field<Grid>(firstWindow, "ParticipantsPage").IsVisible);
        }
        finally
        {
            firstWindow.Close();
        }

        var reopened = new MainWindow(new EventStore(DatabasePath));
        reopened.Show();
        try
        {
            Assert.Equal("Перший старт — Відмітка", reopened.Title);
            var sidebar = Field<Border>(reopened, "Sidebar");
            Assert.Equal(60, sidebar.Width);
            AssertArrowDirection(reopened, -1);
            var label = Assert.Single(Field<Button>(reopened, "ParticipantsNav")
                .GetVisualDescendants().OfType<TextBlock>());
            Assert.False(label.IsVisible);
            ClickField(reopened, "ToggleNavigation");
            Assert.True(label.IsVisible);
            AssertArrowDirection(reopened, 1);
        }
        finally
        {
            reopened.Close();
        }

        static void AssertArrowDirection(Window window, double expected)
        {
            var arrow = Field<Avalonia.Controls.Shapes.Path>(window, "NavigationToggleArrow");
            var targetTransform = arrow.GetBaseValue(Visual.RenderTransformProperty).Value!;
            Assert.Equal(expected, targetTransform.Value.M11, precision: 2);
        }
    }

    [AvaloniaFact]
    public async Task SearchingAndFilteringByUnassignedChipUpdatesAfterAGridEdit()
    {
        var store = new EventStore(DatabasePath);
        var race = CreateRace(store, "Тренування");
        var registered = Row("Ж21", "8123456");
        registered.FamilyName = "Коваль";
        registered.GivenName = "Олена";
        var unassigned = Row("Ж21", "");
        unassigned.FamilyName = "Коваленко";
        store.AddParticipants(race, [registered, unassigned]);

        var window = new MainWindow(store);
        window.Show();
        try
        {
            var search = Field<TextBox>(window, "ParticipantSearch");
            var grid = Field<DataGrid>(window, "ParticipantsGrid");
            search.Text = "123456";
            await FlushUi();
            Assert.Equal("Коваль", Assert.Single(Assert.IsAssignableFrom<IEnumerable<ParticipantRow>>(grid.ItemsSource)).FamilyName);

            search.Text = "ОЛЕНА  коваль";
            Assert.Equal("Коваль", Assert.Single(Assert.IsAssignableFrom<IEnumerable<ParticipantRow>>(grid.ItemsSource)).FamilyName);
            search.Text = "8123 олена";
            Assert.Equal("Коваль", Assert.Single(Assert.IsAssignableFrom<IEnumerable<ParticipantRow>>(grid.ItemsSource)).FamilyName);

            search.Text = "КОВАЛ";
            Field<CheckBox>(window, "WithoutChip").IsChecked = true;
            await FlushUi();
            Assert.Equal("Коваленко", Assert.Single(Assert.IsAssignableFrom<IEnumerable<ParticipantRow>>(grid.ItemsSource)).FamilyName);

            grid.SelectedIndex = 0;
            grid.CurrentColumn = Column(grid, "chip");
            Assert.True(grid.BeginEdit());
            await FlushUi();
            Assert.Single(grid.GetVisualDescendants().OfType<TextBox>()).Text = "8123457";
            Assert.True(grid.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true));
            await FlushUi();

            Assert.Empty(Assert.IsAssignableFrom<IEnumerable<ParticipantRow>>(grid.ItemsSource));
            Assert.Equal("Показано 0 з 2", Field<TextBlock>(window, "ParticipantCount").Text);
            Assert.Equal("8123457", store.GetParticipants(race).Single(row => row.FamilyName == "Коваленко").Chip);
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

            ClickField(window, "CoursesNav");
            await FlushUi();
            var coursesGrid = Field<DataGrid>(window, "CoursesGrid");
            await DoubleClickRow<CourseListRow>(window, coursesGrid, row => row.Course.Id == original.Id);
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

            Assert.Equal("31 42 31", Field<SelectableTextBlock>(window, "SelectedCourseControls").Text);
            Assert.Equal(3, Assert.IsType<CourseListRow>(coursesGrid.SelectedItem).ControlCount);
            ClickField(window, "CopyCourseButton");
            var copyDialog = Assert.Single(window.OwnedWindows.OfType<CourseDialog>());
            Assert.Equal("Оновлена (копія)", Field<TextBox>(copyDialog, "NameInput").Text);
            Assert.Equal(updated.Controls, Field<TextBox>(copyDialog, "ControlsInput").Text);
            Field<TextBox>(copyDialog, "ControlsInput").Text = "31 56";
            Click(copyDialog, "Створити копію");
            await FlushUi();
            var copy = store.GetCourses(race).Single(course => course.Id != original.Id);
            Assert.Equal("31 56", copy.Controls);
            Assert.All(store.GetClasses(race), group => Assert.Equal(original.Id, group.CourseId));

            Assert.Equal(copy.Id, Assert.IsType<CourseListRow>(coursesGrid.SelectedItem).Course.Id);
            ClickField(window, "DeleteCourseButton");
            var delete = Assert.Single(window.OwnedWindows.OfType<ReadoutConfirmationDialog>());
            Assert.Contains(store.GetCourses(race), course => course.Id == copy.Id);
            Click(delete, "Скасувати");
            await FlushUi();
            Assert.Contains(store.GetCourses(race), course => course.Id == copy.Id);

            ClickField(window, "ClassesNav");
            await FlushUi();
            var classesGrid = Field<DataGrid>(window, "ClassesGrid");
            await DoubleClickRow<ClassListRow>(window, classesGrid, row => row.Group.Name == "Ж21");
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

            Assert.Equal("Ж20", Assert.IsType<ClassListRow>(classesGrid.SelectedItem).Group.Name);
            ClickField(window, "CopyClassButton");
            var groupCopy = Assert.Single(window.OwnedWindows.OfType<RaceClassDialog>());
            Assert.Equal("Ж20 (копія)", Field<TextBox>(groupCopy, "NameInput").Text);
            var copyCourse = Field<ComboBox>(groupCopy, "CourseInput");
            Assert.Equal(copy.Id, Assert.IsType<Course>(copyCourse.SelectedItem).Id);
            copyCourse.SelectedItem = Assert.IsAssignableFrom<IEnumerable<Course>>(copyCourse.ItemsSource)
                .Single(course => course.Id == original.Id);
            Assert.False(Field<TextBlock>(groupCopy, "Impact").IsVisible);
            Click(groupCopy, "Створити копію");
            await FlushUi();

            var reloaded = new EventStore(DatabasePath);
            var classes = reloaded.GetClasses(race);
            Assert.Equal(copy.Id, classes.Single(group => group.Name == "Ж20").CourseId);
            Assert.Equal(original.Id, classes.Single(group => group.Name == "Ч21").CourseId);
            var copiedClass = Assert.Single(classes, group => group.Name == "Ж20 (копія)");
            Assert.Equal(original.Id, copiedClass.CourseId);
            Assert.Equal(0, reloaded.GetParticipantCount(race, copiedClass.Id));
            var participant = Assert.Single(reloaded.GetParticipants(race));
            Assert.Equal(participantId, participant.Id);
            Assert.Equal("Ж20", participant.ClassName);
            ClickField(window, "ParticipantsNav");
            var grid = Field<DataGrid>(window, "ParticipantsGrid");
            Assert.Equal("Ж20", Assert.Single(Assert.IsAssignableFrom<IEnumerable<ParticipantRow>>(grid.ItemsSource)).ClassName);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("ClassesNav", "ClassesGrid", typeof(RaceClassDialog))]
    [InlineData("CoursesNav", "CoursesGrid", typeof(CourseDialog))]
    [InlineData("ClubsNav", "ClubsGrid", typeof(ClubDialog))]
    [InlineData("ControlPointsNav", "ControlPointsGrid", typeof(ControlPointDialog))]
    public async Task DirectoriesOpenEditorWithDoubleClickAndF2(string navigation, string table, Type dialogType)
    {
        var store = new EventStore(DatabasePath);
        var race = CreateRace(store, "Тестовий старт");
        store.SaveClub(race, null, "Компас");
        var window = new MainWindow(store);
        window.Show();
        try
        {
            ClickField(window, navigation);
            await FlushUi();
            var grid = Field<DataGrid>(window, table);
            await DoubleClickRow<object>(window, grid, row => ReferenceEquals(grid.CollectionView.Cast<object>().First(), row));
            var dialog = Assert.Single(window.OwnedWindows);
            Assert.IsType(dialogType, dialog);
            dialog.Close();
            await FlushUi();

            Assert.True(grid.Focus());
            window.KeyPress(Key.F2, RawInputModifiers.None, PhysicalKey.F2, null);
            await FlushUi();
            dialog = Assert.Single(window.OwnedWindows);
            Assert.IsType(dialogType, dialog);
            dialog.Close();
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task EmptySetupTablesAndJournalExplainHowToStart()
    {
        var store = new EventStore(DatabasePath);
        store.AddCompetition("Нові змагання", new DateOnly(2027, 4, 17));
        var window = new MainWindow(store);
        window.Show();
        try
        {
            foreach (var (navigation, message) in new[]
            {
                ("CoursesNav", "CoursesEmpty"), ("ClassesNav", "ClassesEmpty"), ("ClubsNav", "ClubsEmpty"),
                ("ControlPointsNav", "ControlPointsEmpty")
            })
            {
                ClickField(window, navigation);
                await FlushUi();
                Assert.True(Field<TextBlock>(window, message).IsEffectivelyVisible);
            }

            ClickField(window, "ReadoutsNav");
            await FlushUi();
            var details = Field<ReadoutDetails>(window, "JournalReadoutDetails");
            Assert.Equal("Деталі з’являться після першої зчитки.", details.FindControl<TextBlock>("OverallStatus")!.Text);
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

    [AvaloniaFact]
    public async Task AllThreeTablesRestoreTheirOwnColumnLayout()
    {
        var store = new EventStore(DatabasePath);
        CreateRace(store, "Змагання");
        var window = new MainWindow(store);
        window.Show();
        double participantChipWidth;
        try
        {
            await FlushUi();
            var participants = Field<DataGrid>(window, "ParticipantsGrid");
            var chip = Column(participants, "chip");
            var chipHeader = Header(participants, chip);
            var resize = chipHeader.TranslatePoint(new Point(chipHeader.Bounds.Width - 2, chipHeader.Bounds.Height / 2), window)!.Value;
            await DragHeader(window, resize, resize + new Vector(43, 0));
            participantChipWidth = chip.Width.Value;
            Assert.True(participantChipWidth > 108);

            chipHeader = Header(participants, chip);
            var original = chipHeader.TranslatePoint(new Rect(chipHeader.Bounds.Size).Center, window)!.Value;
            var firstHeader = Header(participants, Column(participants, "family-name"));
            var destination = firstHeader.TranslatePoint(new Point(8, firstHeader.Bounds.Height / 2), window)!.Value;
            await DragHeader(window, original, destination);
            Assert.Equal(0, chip.DisplayIndex);
            ClickField(window, "ReadoutsNav");
            var readouts = Field<DataGrid>(window, "ReadoutsGrid");
            ChangeColumnLayout(readouts, "chip", 1, 163);
            ClickField(window, "ParticipantsNav");
            var preview = await OpenExcelPreview(window);
            ChangeColumnLayout(Field<DataGrid>(preview, "Preview"), "chip", 2, 172);
            Click(preview, "Скасувати");
            await FlushUi();
        }
        finally
        {
            window.Close();
        }

        var reopened = new MainWindow(new EventStore(DatabasePath));
        reopened.Show();
        try
        {
            AssertColumnLayout(Field<DataGrid>(reopened, "ParticipantsGrid"), "chip", 0, participantChipWidth);
            ClickField(reopened, "ReadoutsNav");
            AssertColumnLayout(Field<DataGrid>(reopened, "ReadoutsGrid"), "chip", 1, 163);
            ClickField(reopened, "ParticipantsNav");
            var preview = await OpenExcelPreview(reopened);
            var grid = Field<DataGrid>(preview, "Preview");
            AssertColumnLayout(grid, "chip", 2, 172);
            var row = Assert.Single(Assert.IsAssignableFrom<IEnumerable<ParticipantRow>>(grid.ItemsSource));
            Assert.Equal("Коваль", row.FamilyName);
            Assert.Equal("25", row.Chip);
            Click(preview, "Скасувати");
            await FlushUi();
        }
        finally
        {
            reopened.Close();
        }
    }

    [AvaloniaFact]
    public async Task OtherTablesRestoreIndependentColumnLayouts()
    {
        var store = new EventStore(DatabasePath);
        CreateRace(store, "Змагання");
        var competition = Assert.Single(store.GetCompetitions());
        var layouts = new (string Grid, string Key, double Width)[]
        {
            ("ClassesGrid", "participants", 159),
            ("RogaineTeamsGrid", "participants", 161),
            ("StartProtocolGrid", "club", 164),
            ("ClubsGrid", "participants", 165),
            ("ControlPointsGrid", "code", 167)
        };
        var window = new MainWindow(store);
        window.Show();
        double lengthWidth;
        try
        {
            ClickField(window, "CoursesNav");
            await FlushUi();
            var courses = Field<DataGrid>(window, "CoursesGrid");
            var length = Column(courses, "length");
            var header = Header(courses, length);
            var resize = header.TranslatePoint(new Point(header.Bounds.Width - 2, header.Bounds.Height / 2), window)!.Value;
            await DragHeader(window, resize, resize + new Vector(40, 0));
            lengthWidth = length.Width.Value;
            Assert.True(lengthWidth > 115);
            header = Header(courses, length);
            var start = header.TranslatePoint(new Rect(header.Bounds.Size).Center, window)!.Value;
            var first = Header(courses, Column(courses, "name"));
            var destination = first.TranslatePoint(new Point(8, first.Bounds.Height / 2), window)!.Value;
            await DragHeader(window, start, destination);
            Assert.Equal(0, length.DisplayIndex);

            foreach (var (grid, key, width) in layouts)
                ChangeColumnLayout(Field<DataGrid>(window, grid), key, 0, width);
            ChangeColumnLayout(ComparisonGrid(window, "JournalReadoutDetails"), "recorded", 0, 153);
            ChangeColumnLayout(ComparisonGrid(window, "ParticipantReadoutDetails"), "recorded", 1, 151);

            var draw = new StartDrawDialog(store, competition, automatic: true);
            draw.Show();
            ChangeColumnLayout(Field<DataGrid>(draw, "Preview"), "time", 2, 146);
            ChangeColumnLayout(Field<DataGrid>(draw, "GroupWindows"), "last-start", 0, 150);
            draw.Close();
        }
        finally
        {
            window.Close();
        }

        var reopenedStore = new EventStore(DatabasePath);
        var reopened = new MainWindow(reopenedStore);
        reopened.Show();
        try
        {
            AssertColumnLayout(Field<DataGrid>(reopened, "CoursesGrid"), "length", 0, lengthWidth);
            foreach (var (grid, key, width) in layouts)
                AssertColumnLayout(Field<DataGrid>(reopened, grid), key, 0, width);
            AssertColumnLayout(ComparisonGrid(reopened, "JournalReadoutDetails"), "recorded", 0, 153);
            AssertColumnLayout(ComparisonGrid(reopened, "ParticipantReadoutDetails"), "recorded", 1, 151);
            var draw = new StartDrawDialog(reopenedStore, competition, automatic: true);
            draw.Show();
            AssertColumnLayout(Field<DataGrid>(draw, "Preview"), "time", 2, 146);
            AssertColumnLayout(Field<DataGrid>(draw, "GroupWindows"), "last-start", 0, 150);
            draw.Close();
        }
        finally
        {
            reopened.Close();
        }

        static DataGrid ComparisonGrid(MainWindow owner, string panel) =>
            Field<ReadoutDetails>(owner, panel).FindControl<DataGrid>("ComparisonRows")!;
    }

    [AvaloniaFact]
    public async Task DirectoryHeadersSortNumbersAndCoordinatesAndKeepTheSelectedEntryOnRefresh()
    {
        var store = new EventStore(DatabasePath);
        var race = store.AddCompetition("Рогейн", new DateOnly(2027, 4, 17), CompetitionFormat.TeamRogaine);
        store.ImportCourses(race,
        [
            new CourseImportChange("Альфа", Enumerable.Range(41, 10).Select(code => new CourseControl(code.ToString(), code)).ToArray(),
                LengthMeters: 10_000),
            new CourseImportChange("Бета", [new("41", 41), new("42", 42)], LengthMeters: 2_000)
        ]);
        store.AddCourse(race, "Гамма", "41");
        var courses = store.GetCourses(race);
        var alpha = store.AddClass(race, "Альфа", courses.Single(course => course.Name == "Альфа").Id);
        var beta = store.AddClass(race, "Бета", courses.Single(course => course.Name == "Бета").Id);
        store.AddParticipants(race, Enumerable.Range(1, 12).Select(index => new ParticipantRow
        {
            FamilyName = $"Учасник {index}",
            GivenName = "Тест",
            ClassName = index <= 10 ? "Альфа" : "Бета",
            Club = index <= 10 ? "Альфа" : "Бета"
        }).ToArray());
        var participants = store.GetParticipants(race);
        var largeTeam = store.SaveRogaineTeam(race, null, 10, "Альфа", alpha,
            participants.Where(row => row.ClassName == "Альфа").Select(row => row.Id).ToArray());
        store.SaveRogaineTeam(race, null, 2, "Бета", beta, participants.Where(row => row.ClassName == "Бета").Select(row => row.Id).ToArray());
        store.UpdateControlPoint(race, new ControlPoint("Бета", 2, Position: new(2, 2), MapPosition: new(2, 2)), 10);
        store.UpdateControlPoint(race, new ControlPoint("Альфа", 10, Position: new(2, 10), MapPosition: new(2, 10)), 2);
        store.UpdateControlPoint(race, new ControlPoint("Гамма", 3, Position: new(10, 1), MapPosition: new(10, 1)), 3);
        store.UpdateControlPoint(race, new ControlPoint("Старт", null, Kind: "Start"));

        var window = new MainWindow(store) { Width = 1450 };
        window.Show();
        try
        {
            var classes = await Open("ClassesNav", "ClassesGrid");
            await AssertOrders(classes, "participants", () => classes.CollectionView.Cast<ClassListRow>().Select(row => row.ParticipantCount),
                [2, 10], [10, 2]);
            await AssertOrders(classes, "name", () => classes.CollectionView.Cast<ClassListRow>().Select(row => row.Group.Name),
                ["Альфа", "Бета"], ["Бета", "Альфа"]);

            var teams = await Open("TeamRogaineNav", "RogaineTeamsGrid");
            await AssertOrders(teams, "number", () => teams.CollectionView.Cast<RogaineTeam>().Select(team => team.Number),
                [2, 10], [10, 2]);
            await AssertOrders(teams, "participants", () => teams.CollectionView.Cast<RogaineTeam>().Select(team => team.MemberCount),
                [2, 10], [10, 2]);
            await ClickHeader(window, teams, Column(teams, "participants"));
            teams.SelectedItem = teams.CollectionView.Cast<RogaineTeam>().Single(team => team.Id == largeTeam);

            var clubs = await Open("ClubsNav", "ClubsGrid");
            await AssertOrders(clubs, "participants", () => clubs.CollectionView.Cast<Club>().Select(club => club.ParticipantCount),
                [2L, 10L], [10L, 2L]);
            clubs.SelectedItem = clubs.CollectionView.Cast<Club>().Single(club => club.Name == "Бета");

            var distances = await Open("CoursesNav", "CoursesGrid");
            await AssertOrders(distances, "length", () => distances.CollectionView.Cast<CourseListRow>().Select(row => row.Course.LengthMeters),
                [2_000d, 10_000d, null], [10_000d, 2_000d, null]);
            await AssertOrders(distances, "controls", () => distances.CollectionView.Cast<CourseListRow>().Select(row => row.ControlCount),
                [1, 2, 10], [10, 2, 1]);

            var points = await Open("ControlPointsNav", "ControlPointsGrid");
            IEnumerable<ControlPoint> FixturePoints() => points.CollectionView.Cast<ControlPoint>()
                .Where(point => point.Code is null or 2 or 3 or 10);
            await AssertOrders(points, "code", () => FixturePoints().Select(point => point.Code), [2, 3, 10, null], [10, 3, 2, null]);
            await AssertOrders(points, "points", () => FixturePoints().Select(point => point.Points), [2, 3, 10, null], [10, 3, 2, null]);
            foreach (var key in new[] { "geo-position", "map-position" })
                await AssertOrders(points, key, () => FixturePoints().Select(point => point.Code), [2, 10, 3, null], [3, 10, 2, null]);

            await Open("ClubsNav", "ClubsGrid");
            Assert.Equal("Бета", Assert.IsType<Club>(clubs.SelectedItem).Name);
            await Open("TeamRogaineNav", "RogaineTeamsGrid");
            Assert.Equal(largeTeam, Assert.IsType<RogaineTeam>(teams.SelectedItem).Id);
            Assert.Equal([10, 2], teams.CollectionView.Cast<RogaineTeam>().Select(team => team.MemberCount));
        }
        finally
        {
            window.Close();
        }

        async Task<DataGrid> Open(string navigation, string grid)
        {
            ClickField(window, navigation);
            await FlushUi();
            return Field<DataGrid>(window, grid);
        }

        async Task AssertOrders<T>(DataGrid grid, string key, Func<IEnumerable<T>> values, T[] ascending, T[] descending)
        {
            var column = Column(grid, key);
            await ClickHeader(window, grid, column);
            Assert.Equal(ascending, values());
            await ClickHeader(window, grid, column);
            Assert.Equal(descending, values());
            await ClickHeader(window, grid, column);
            Assert.Equal(ascending, values());
        }
    }

    [AvaloniaFact]
    public async Task ParticipantHeaderSortsChipNumbersAndKeepsEmptyChipsLastAfterFilteringAndEditing()
    {
        var store = new EventStore(DatabasePath);
        var race = CreateRace(store, "Змагання");
        store.AddParticipants(race,
        [
            new ParticipantRow { FamilyName = "Коваль", GivenName = "Олена", ClassName = "Ж21", Chip = "12" },
            new ParticipantRow { FamilyName = "Ковальчук", GivenName = "Ірина", ClassName = "Ж21", Chip = "" },
            new ParticipantRow { FamilyName = "Коваленко", GivenName = "Софія", ClassName = "Ж21", Chip = "2" },
            new ParticipantRow { FamilyName = "Мельник", GivenName = "Марія", ClassName = "Ж21", Chip = "101" }
        ]);
        var window = new MainWindow(store);
        window.Show();
        try
        {
            await FlushUi();
            var grid = Field<DataGrid>(window, "ParticipantsGrid");
            var chip = Column(grid, "chip");
            await ClickHeader(window, grid, chip);
            Assert.Equal(["2", "12", "101", ""], grid.CollectionView.Cast<ParticipantRow>().Select(row => row.Chip));

            await ClickHeader(window, grid, chip);
            Assert.Equal(["101", "12", "2", ""], grid.CollectionView.Cast<ParticipantRow>().Select(row => row.Chip));

            var search = Field<TextBox>(window, "ParticipantSearch");
            search.Text = "Ков";
            await FlushUi();
            Assert.Equal(["12", "2", ""], grid.CollectionView.Cast<ParticipantRow>().Select(row => row.Chip));

            var withoutChip = Field<CheckBox>(window, "WithoutChip");
            withoutChip.IsChecked = true;
            Assert.Equal("", Assert.Single(grid.CollectionView.Cast<ParticipantRow>()).Chip);
            withoutChip.IsChecked = false;
            search.Clear();
            await FlushUi();
            Assert.Equal(["101", "12", "2", ""], grid.CollectionView.Cast<ParticipantRow>().Select(row => row.Chip));

            grid.SelectedIndex = 1;
            grid.CurrentColumn = chip;
            Assert.True(grid.BeginEdit());
            await FlushUi();
            Assert.Single(grid.GetVisualDescendants().OfType<TextBox>()).Text = "250";
            Assert.True(grid.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true));
            await FlushUi();
            Assert.Equal(["250", "101", "2", ""], grid.CollectionView.Cast<ParticipantRow>().Select(row => row.Chip));
            Assert.Equal("Коваль", Assert.IsType<ParticipantRow>(grid.SelectedItem).FamilyName);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RentalCheckboxSavesAndNextRowSelectsOnFirstClick(bool rentalRowAlreadySelected, bool sortByRental)
    {
        var store = new EventStore(DatabasePath);
        var race = CreateRace(store, "Змагання");
        store.AddParticipants(race,
        [
            new ParticipantRow { FamilyName = "Коваль", GivenName = "Олена", ClassName = "Ж21", Chip = "12" },
            new ParticipantRow { FamilyName = "Мельник", GivenName = "Ірина", ClassName = "Ж21", Chip = "25" },
            new ParticipantRow { FamilyName = "Савчук", GivenName = "Софія", ClassName = "Ж21", Chip = "101" }
        ]);
        var window = new MainWindow(store) { Width = 1550 };
        window.Show();
        try
        {
            var grid = Field<DataGrid>(window, "ParticipantsGrid");
            await FlushUi();
            if (sortByRental)
                await ClickHeader(window, grid, Column(grid, "chip-rented"));
            var selectedName = rentalRowAlreadySelected ? "Мельник" : "Коваль";
            grid.SelectedItem = Assert.Single(grid.CollectionView.Cast<ParticipantRow>(), row => row.FamilyName == selectedName);
            await FlushUi();
            CheckBox Rental() => Assert.Single(grid.GetVisualDescendants().OfType<CheckBox>(),
                box => box.IsEffectivelyVisible && box.DataContext is ParticipantRow { FamilyName: "Мельник" });
            Assert.True(Rental().IsChecked);

            await ClickControl(window, Rental());
            Assert.False(Rental().IsChecked);
            var participants = store.GetParticipants(race);
            Assert.False(Assert.Single(participants, row => row.FamilyName == "Мельник").IsChipRented);
            Assert.All(participants.Where(row => row.FamilyName != "Мельник"), row => Assert.True(row.IsChipRented));
            if (sortByRental)
                Assert.Equal("Мельник", grid.CollectionView.Cast<ParticipantRow>().First().FamilyName);

            var next = Assert.Single(grid.GetVisualDescendants().OfType<TextBlock>(),
                text => text.IsEffectivelyVisible && text.Text == "Савчук");
            await ClickControl(window, next);
            Assert.Equal("Савчук", Assert.IsType<ParticipantRow>(grid.SelectedItem).FamilyName);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExcelPreviewChangesRentalAndSelectsTheNextRowOnFirstClick(bool rentalRowAlreadySelected)
    {
        var store = new EventStore(DatabasePath);
        var race = CreateRace(store, "Змагання");
        var window = new MainWindow(store);
        window.Show();
        try
        {
            await window.Clipboard!.SetTextAsync(
                "Прізвище\tІм’я\tГрупа\tКлуб\tЧип\tІнший клуб\n"
                + "Коваль\tОлена\tЖ21\tКомпас\t12\tОрієнтир\n"
                + "Мельник\tІрина\tЖ21\tКомпас\t25\tОрієнтир\n"
                + "Савчук\tСофія\tЖ21\tКомпас\t101\tОрієнтир");
            ClickField(window, "PasteButton");
            await FlushUi();

            var dialog = Assert.Single(window.OwnedWindows.OfType<ImportDialog>());
            var grid = Field<DataGrid>(dialog, "Preview");
            var selectedName = rentalRowAlreadySelected ? "Мельник" : "Коваль";
            grid.SelectedItem = Assert.Single(grid.CollectionView.Cast<ParticipantRow>(), row => row.FamilyName == selectedName);
            await FlushUi();
            CheckBox Rental() => Assert.Single(grid.GetVisualDescendants().OfType<CheckBox>(),
                box => box.IsEffectivelyVisible && box.DataContext is ParticipantRow { FamilyName: "Мельник" });
            Assert.True(Rental().IsChecked);

            await ClickControl(dialog, Rental());
            Assert.False(Rental().IsChecked);
            Assert.False(Assert.Single(grid.CollectionView.Cast<ParticipantRow>(), row => row.FamilyName == "Мельник").IsChipRented);
            Assert.Empty(store.GetParticipants(race));

            var next = Assert.Single(grid.GetVisualDescendants().OfType<TextBlock>(),
                text => text.IsEffectivelyVisible && text.Text == "Савчук");
            await ClickControl(dialog, next);
            Assert.Equal("Савчук", Assert.IsType<ParticipantRow>(grid.SelectedItem).FamilyName);

            Field<ComboBox>(dialog, "ClubSource").SelectedIndex = 6;
            await FlushUi();
            Assert.False(Rental().IsChecked);
            Assert.True(Field<Button>(dialog, "ImportButton").IsEnabled);
            ClickField(dialog, "ImportButton");
            await FlushUi();

            var participants = store.GetParticipants(race);
            Assert.Equal(3, participants.Count);
            Assert.False(Assert.Single(participants, row => row.FamilyName == "Мельник").IsChipRented);
            Assert.All(participants.Where(row => row.FamilyName != "Мельник"), row => Assert.True(row.IsChipRented));
            Assert.All(participants, row => Assert.Equal("Орієнтир", row.Club));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ParticipantRentalRoundTripsThroughTheExcelClipboardAsOneOrZero()
    {
        var store = new EventStore(DatabasePath);
        var race = CreateRace(store, "Змагання");
        var window = new MainWindow(store);
        window.Show();
        try
        {
            await window.Clipboard!.SetTextAsync(
                "Оренда\tПрізвище\tІм’я\tГрупа\tЧип\tКлуб\n" +
                "0\tКоваль\tОлена\tЖ21\t121\tКомпас\n" +
                "1\tЛис\tІрина\tЖ21\t122\tКомпас\n" +
                "\tСавчук\tСофія\tЖ21\t123\tКомпас\n" +
                "2\tТкаченко\tМарія\tЖ21\t124\tКомпас");
            ClickField(window, "PasteButton");
            await FlushUi();
            var dialog = Assert.Single(window.OwnedWindows.OfType<ImportDialog>());
            var preview = Field<DataGrid>(dialog, "Preview");
            var rows = preview.ItemsSource!.Cast<ParticipantRow>().ToArray();
            Assert.Equal(1, Field<ComboBox>(dialog, "RentalSource").SelectedIndex);
            Assert.Equal([false, true, true], rows.Take(3).Select(row => row.IsChipRented));
            Assert.Contains("1 або 0", rows[3].Error);
            Assert.False(Field<Button>(dialog, "ImportButton").IsEnabled);

            var invalidRental = Assert.Single(preview.GetVisualDescendants().OfType<CheckBox>(),
                box => box.IsEffectivelyVisible && box.DataContext == rows[3]);
            await ClickControl(dialog, invalidRental);
            Assert.Empty(rows[3].Error);
            Assert.False(rows[3].IsChipRented);
            Assert.True(Field<Button>(dialog, "ImportButton").IsEnabled);

            preview.SelectedItem = rows[0];
            Assert.Equal("0", await CopyRentalValue(dialog, preview));
            ClickField(dialog, "ImportButton");
            await FlushUi();
            Assert.Empty(window.OwnedWindows);
            Assert.Equal([false, true, true, false], store.GetParticipants(race).OrderBy(row => row.Chip).Select(row => row.IsChipRented));

            var grid = Field<DataGrid>(window, "ParticipantsGrid");
            foreach (var (surname, expected) in new[] { ("Коваль", "0"), ("Лис", "1") })
            {
                grid.SelectedItem = Assert.Single(grid.ItemsSource!.Cast<ParticipantRow>(), row => row.FamilyName == surname);
                Assert.Equal(expected, await CopyRentalValue(window, grid));
            }
        }
        finally
        {
            window.Close();
        }

        static async Task<string> CopyRentalValue(Window owner, DataGrid grid)
        {
            await owner.Clipboard!.SetTextAsync("");
            Assert.True(grid.Focus());
            owner.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, "c");
            await FlushUi();
            var text = await owner.Clipboard!.TryGetTextAsync();
            Assert.Contains('\t', text!);
            var table = ClipboardTable.Parse(text!);
            Assert.True(table.HasHeader);
            var rental = table.DefaultColumn(ClipboardTable.RentalField, hasHeader: true);
            Assert.True(rental >= 0);
            var lines = text!.TrimEnd('\r', '\n').Split('\n');
            return lines[1].Split('\t')[rental].Trim();
        }
    }

    private static async Task<ImportDialog> OpenExcelPreview(Window window)
    {
        await window.Clipboard!.SetTextAsync("Прізвище\tІм’я\tГрупа\tЧип\nКоваль\tМарія\tЖ21\t25");
        ClickField(window, "PasteButton");
        await FlushUi();
        return Assert.Single(window.OwnedWindows.OfType<ImportDialog>());
    }

    [AvaloniaFact]
    public async Task IndividualStartNumbersRoundTripThroughExcelAndFlagConflictsInPreview()
    {
        var store = new EventStore(DatabasePath);
        var race = CreateRace(store, "Змагання");
        var registered = Row("Ж21", "");
        registered.StartNumber = "19";
        store.AddParticipants(race, [registered]);
        var window = new MainWindow(store);
        window.Show();
        try
        {
            var clipboard = window.Clipboard!;
            await clipboard.SetTextAsync("№\tПрізвище\tІм’я\tГрупа\tКлуб\n" +
                "25\tКоваль\tОлена\tЖ21\tКомпас\n025\tЛис\tІрина\tЖ21\tКомпас\n" +
                "\tСавчук\tСофія\tЖ21\tКомпас\n19\tТкаченко\tМарія\tЖ21\tКомпас");
            ClickField(window, "PasteButton");
            await FlushUi();
            var dialog = Assert.Single(window.OwnedWindows.OfType<ImportDialog>());
            var preview = Field<DataGrid>(dialog, "Preview");
            var rows = preview.ItemsSource!.Cast<ParticipantRow>().ToArray();
            Assert.Equal(1, Field<ComboBox>(dialog, "StartNumberSource").SelectedIndex);
            Assert.All(rows.Take(2), row => Assert.Contains("повторюється", row.Error));
            Assert.Empty(rows[2].Error);
            Assert.Contains("уже призначено", rows[3].Error);
            Assert.False(Field<Button>(dialog, "ImportButton").IsEnabled);

            await EditNumber(1, "26");
            await EditNumber(3, "27");
            Field<ComboBox>(dialog, "ClubSource").SelectedIndex = 0;
            Assert.True(Field<Button>(dialog, "ImportButton").IsEnabled);
            ClickField(dialog, "ImportButton");
            await FlushUi();
            Assert.Empty(window.OwnedWindows);
            var saved = store.GetParticipants(race);
            Assert.Equal("25", Assert.Single(saved, row => row.FamilyName == "Коваль").StartNumber);
            Assert.Equal("27", Assert.Single(saved, row => row.FamilyName == "Ткаченко").StartNumber);

            var grid = Field<DataGrid>(window, "ParticipantsGrid");
            foreach (var (surname, expected) in new[] { ("Лис", "26"), ("Савчук", "") })
            {
                grid.SelectedItem = Assert.Single(grid.ItemsSource!.Cast<ParticipantRow>(), row => row.FamilyName == surname);
                await clipboard.SetTextAsync("");
                Assert.True(grid.Focus());
                window.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, "c");
                await FlushUi();
                var table = ClipboardTable.Parse(Assert.IsType<string>(await clipboard.TryGetTextAsync()));
                var mapping = Enumerable.Range(0, ClipboardTable.FieldCount)
                    .Select(field => table.DefaultColumn(field, hasHeader: true)).ToArray();
                Assert.True(mapping[ClipboardTable.StartNumberField] >= 0);
                Assert.Equal(expected, Assert.Single(table.CreateRows(mapping, hasHeader: true)).StartNumber);
            }

            async Task EditNumber(int rowIndex, string number)
            {
                preview.SelectedIndex = rowIndex;
                preview.CurrentColumn = Column(preview, "start-number");
                Assert.True(preview.BeginEdit());
                await FlushUi();
                Assert.Single(preview.GetVisualDescendants().OfType<TextBox>()).Text = number;
                Assert.True(preview.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true));
            }
        }
        finally
        {
            window.Close();
        }
    }

    private static DataGridColumn Column(DataGrid grid, string key) =>
        Assert.Single(grid.Columns, column => Equals(key, column.ColumnKey));

    private static void ChangeColumnLayout(DataGrid grid, string key, int displayIndex, double width)
    {
        Assert.True(grid.CanUserReorderColumns);
        Assert.True(grid.CanUserResizeColumns);
        var column = Column(grid, key);
        column.DisplayIndex = displayIndex;
        column.Width = new DataGridLength(width);
    }

    private static void AssertColumnLayout(DataGrid grid, string key, int displayIndex, double width)
    {
        var column = Column(grid, key);
        Assert.Equal(displayIndex, column.DisplayIndex);
        Assert.Equal(DataGridLengthUnitType.Pixel, column.Width.UnitType);
        Assert.Equal(width, column.Width.Value, precision: 2);
    }

    private static Task ClickHeader(Window window, DataGrid grid, DataGridColumn column) =>
        ClickControl(window, Header(grid, column));

    private static async Task ClickControl(Window window, Control control)
    {
        var point = control.TranslatePoint(new Rect(control.Bounds.Size).Center, window)!.Value;
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        await FlushUi();
    }

    private static DataGridColumnHeader Header(DataGrid grid, DataGridColumn column) =>
        Assert.Single(grid.GetVisualDescendants().OfType<DataGridColumnHeader>(), header => Equals(header.Content, column.Header));

    private static async Task DragHeader(Window window, Point from, Point to)
    {
        window.MouseMove(from);
        window.MouseDown(from, MouseButton.Left);
        window.MouseMove(from + (to - from) / 2, RawInputModifiers.LeftMouseButton);
        window.MouseMove(to, RawInputModifiers.LeftMouseButton);
        window.MouseUp(to, MouseButton.Left);
        await FlushUi();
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

    private static void ClickField(Window window, string name) =>
        Field<Button>(window, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Click(Window window, string label) => Assert.Single(window.GetVisualDescendants().OfType<Button>(),
        button => Equals(button.Content, label)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task DoubleClickRow<T>(Window window, DataGrid grid, Func<T, bool> matches)
    {
        var row = Assert.Single(grid.GetVisualDescendants().OfType<DataGridRow>(), row => row.DataContext is T item && matches(item));
        var point = row.TranslatePoint(new Point(24, row.Bounds.Height / 2), window)!.Value;
        for (var click = 0; click < 2; click++)
        {
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
        }
        await FlushUi();
    }

    private static async Task FlushUi() => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _directory.Delete(recursive: true);
    }
}
