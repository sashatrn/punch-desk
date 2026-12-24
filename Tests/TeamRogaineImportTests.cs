using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;
using PunchDesk.Views;
using Xunit;

namespace PunchDesk.Tests;

public sealed class TeamRogaineImportTests : IDisposable
{
    private static readonly DateOnly RaceDate = new(2027, 4, 17);
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("punchdesk-team-import-");
    private string DatabasePath => Path.Combine(_directory.FullName, "test.db");

    [AvaloniaFact]
    public async Task ExcelPreviewDistinguishesTeamsAndClubsAndResolvesEditedConflicts()
    {
        var (store, race, open) = CreateRace();
        var existing = ExistingTeam(store, race, open, 2, "Обрій", "Капітан");
        ExistingTeam(store, race, open, 3, "Дубль", "Перший");
        ExistingTeam(store, race, open, 4, "дубль", "Другий");
        var window = new MainWindow(store);
        window.Show();
        try
        {
            Click(window, "ParticipantsNav");
            await window.Clipboard!.SetTextAsync(
                "Прізвище\tІм’я\tГрупа\tКоманда\tКлуб\tЧип\tОренда\n" +
                "Коваль\tОлена\tВідкрита\tСтежка\tПульс\t9101\t0\n" +
                "Савчук\tНазар\tвідкрита\t стЕжка \tПульс\t9102\t1\n" +
                "Лис\tОлена\tВідкрита\t  обрій  \tМаяк\t9103\n" +
                "Гончар\tІлля\tЮніори\tСтежка\t\t9104\n" +
                "Дудар\tМикола\tВідкрита\tДубль\t\t9105\n" +
                "Мельник\tІрина\tВідкрита\t\tПульс\t9106");
            Click(window, "PasteButton");
            await Flush();
            var dialog = Assert.Single(window.OwnedWindows.OfType<ImportDialog>());
            Assert.True(dialog.FindControl<CheckBox>("HasHeader")!.IsChecked);
            Assert.Equal(4, dialog.FindControl<ComboBox>("TeamSource")!.SelectedIndex);
            Assert.Equal(5, dialog.FindControl<ComboBox>("ClubSource")!.SelectedIndex);
            Assert.Equal(7, dialog.FindControl<ComboBox>("RentalSource")!.SelectedIndex);
            var grid = dialog.FindControl<DataGrid>("Preview")!;
            var rows = grid.ItemsSource!.Cast<ParticipantRow>().ToArray();
            var import = dialog.FindControl<Button>("ImportButton")!;
            var summary = dialog.FindControl<TextBlock>("Summary")!;
            Assert.False(import.IsEnabled);
            Assert.Contains("різних груп", rows[0].Error);
            Assert.Contains("різних груп", rows[3].Error);
            Assert.Contains("кілька команд", rows[4].Error);
            Assert.Contains("№ 3, № 4", rows[4].Error);
            Assert.Equal("До наявної команди № 2", rows[2].TeamImportStatus);
            Assert.Equal("Без команди", rows[5].TeamImportStatus);

            await EditTeam(3, "Маяк");
            await EditTeam(4, "");
            Assert.All(rows, row => Assert.Empty(row.Error));
            Assert.Equal("Нова команда", rows[0].TeamImportStatus);
            Assert.Equal("Нова команда", rows[1].TeamImportStatus);
            Assert.Contains("Нові команди: 2 · Наявні команди: 1 · Без команди: 2", summary.Text);
            Assert.True(import.IsEnabled);
            Click(dialog, "ImportButton");
            await Flush();
            Assert.Empty(window.OwnedWindows);

            var reopened = new EventStore(DatabasePath);
            var teams = reopened.GetRogaineTeams(race);
            var trail = Assert.Single(teams, team => team.Name == "Стежка");
            Assert.Equal(1, trail.Number);
            Assert.Equal(["Коваль Олена", "Савчук Назар"], trail.Members.Select(member => member.Name));
            Assert.Equal("Гончар Ілля", Assert.Single(Assert.Single(teams, team => team.Name == "Маяк").Members).Name);
            Assert.Equal(["Капітан Тест", "Лис Олена"], Assert.Single(teams, team => team.Id == existing).Members.Select(member => member.Name));
            var participants = reopened.GetParticipants(race);
            Assert.Equal("Маяк", Assert.Single(participants, row => row.Chip == "9103").Club);
            Assert.Equal("Пульс", Assert.Single(participants, row => row.Chip == "9101").Club);
            Assert.False(Assert.Single(participants, row => row.Chip == "9101").IsChipRented);
            Assert.True(Assert.Single(participants, row => row.Chip == "9102").IsChipRented);
            var assigned = teams.SelectMany(team => team.Members).Select(member => member.ParticipantId).ToHashSet();
            Assert.All(participants.Where(row => row.Chip is "9105" or "9106"), row => Assert.DoesNotContain(row.Id, assigned));

            async Task EditTeam(int rowIndex, string name)
            {
                grid.SelectedIndex = rowIndex;
                grid.CurrentColumn = Assert.Single(grid.Columns, column => Equals(column.ColumnKey, "team"));
                grid.ScrollIntoView(rows[rowIndex], grid.CurrentColumn);
                Assert.True(grid.BeginEdit());
                await Flush();
                Assert.Single(grid.GetVisualDescendants().OfType<TextBox>(), text => text.IsVisible).Text = name;
                Assert.True(grid.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true));
                await Flush();
            }
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void ImportsExplicitNumbersAndInheritsGroupsWithoutChangingTheClipboardRows()
    {
        var (store, race, open) = CreateRace();
        var existing = ExistingTeam(store, race, open, 9, "Обрій", "Капітан");
        ParticipantRow[] rows =
        [
            Row("Бондар", "Довільний номер"),
            Row("Лис", "Маяк", group: "", number: "1"),
            Row("Коваль", "маяк", group: "Юніори"),
            Row("Мельник", "обрій", group: "Юніори", number: "9"),
            Row("Ткаченко", "", group: "", number: "9"),
            Row("Савчук", "", group: "")
        ];
        var invalid = store.PreviewRogaineTeamImport(race, rows);
        Assert.All(rows.Take(5), row => Assert.Empty(row.Error));
        Assert.Contains("наявну групу", rows[5].Error);
        Assert.Throws<RegistrationException>(() => store.ImportRogaineTeamParticipants(race, rows, invalid));

        rows[5].ClassName = "Юніори";
        rows[3].ImportTeamName = "Інша назва";
        store.PreviewRogaineTeamImport(race, rows);
        Assert.Contains("належить команді «Обрій»", rows[3].Error);
        rows[3].ImportTeamName = "обрій";

        var preview = store.PreviewRogaineTeamImport(race, rows);
        Assert.All(rows, row => Assert.Empty(row.Error));
        Assert.Equal("", rows[1].ClassName);
        Assert.Contains("Юніори", rows[1].TeamImportStatus);
        Assert.Equal(existing, preview.Targets[3]!.TeamId);
        store.ImportRogaineTeamParticipants(race, rows, preview);

        var teams = store.GetRogaineTeams(race);
        Assert.Equal([1, 2, 9], teams.Select(team => team.Number));
        Assert.Equal(2, teams[0].MemberCount);
        Assert.Equal("Юніори", teams[0].ClassName);
        Assert.Equal(3, teams[2].MemberCount);
        var participants = store.GetParticipants(race);
        Assert.Equal("Відкрита", Assert.Single(participants, row => row.FamilyName == "Мельник").ClassName);
        Assert.Equal("Юніори", Assert.Single(participants, row => row.FamilyName == "Лис").ClassName);
        Assert.Null(Assert.Single(participants, row => row.FamilyName == "Савчук").TeamLabel);
    }

    [AvaloniaFact]
    public async Task ParticipantGridCopiesSeparateTeamFieldsThatExcelImportReadsBack()
    {
        var (store, race, open) = CreateRace();
        ExistingTeam(store, race, open, 27, "Обрій", "Капітан");
        store.AddParticipants(race, [Row("Лис", "")]);
        var window = new MainWindow(store);
        window.Show();
        try
        {
            await Flush();
            var grid = window.FindControl<DataGrid>("ParticipantsGrid")!;
            Assert.True(Assert.Single(grid.Columns, column => Equals(column.ColumnKey, "team")).IsVisible);
            var participants = grid.ItemsSource!.Cast<ParticipantRow>().ToArray();
            Assert.Equal("№ 27 · Обрій", participants[0].TeamLabel);
            Assert.Null(participants[1].TeamLabel);
            var unassigned = await CopyParticipant(participants[1]);
            var table = await CopyParticipant(participants[0]);
            Assert.Equal(-1, table.DefaultColumn(ClipboardTable.StartNumberField, hasHeader: true));
            var mapping = Enumerable.Range(0, ClipboardTable.TeamNumberField + 1)
                .Select(field => table.DefaultColumn(field, hasHeader: true, includeTeam: true)).ToArray();
            Assert.All(mapping, column => Assert.True(column >= 0));
            var blank = Assert.Single(unassigned.CreateRows(mapping, hasHeader: true));
            Assert.Equal("", blank.ImportTeamName);
            Assert.Equal("", blank.ImportTeamNumber);
            var row = Assert.Single(table.CreateRows(mapping, hasHeader: true));
            Assert.Equal("Обрій", row.ImportTeamName);
            Assert.Equal("27", row.ImportTeamNumber);
            Assert.Equal("Відкрита", row.ClassName);

            var clipboard = window.Clipboard!;
            var lines = (await clipboard.TryGetTextAsync())!.TrimEnd('\r', '\n').Split('\n');
            await clipboard.SetTextAsync($"{lines[0].TrimEnd('\r')}\t№\n{lines[1]}\t100");
            Click(window, "PasteButton");
            await Flush();
            var dialog = Assert.Single(window.OwnedWindows.OfType<ImportDialog>());
            Assert.Equal(mapping[ClipboardTable.TeamNumberField] + 1, dialog.FindControl<ComboBox>("TeamNumberSource")!.SelectedIndex);
            var preview = dialog.FindControl<DataGrid>("Preview")!;
            Assert.False(dialog.FindControl<StackPanel>("StartNumberSourcePanel")!.IsVisible);
            Assert.DoesNotContain(preview.Columns, column => Equals(column.ColumnKey, "start-number"));
            var imported = Assert.Single(preview.ItemsSource!.Cast<ParticipantRow>());
            Assert.Equal("До наявної команди № 27", imported.TeamImportStatus);
            Assert.Empty(imported.StartNumber!);

            async Task<ClipboardTable> CopyParticipant(ParticipantRow participant)
            {
                grid.SelectedItem = participant;
                var clipboard = window.Clipboard!;
                await clipboard.SetTextAsync("");
                Assert.True(grid.Focus());
                window.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, "c");
                await Flush();
                return ClipboardTable.Parse(Assert.IsType<string>(await clipboard.TryGetTextAsync()));
            }
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void RejectsChangedTeamTargetsUntilThePreviewIsRefreshed()
    {
        var (store, race, open) = CreateRace();
        ParticipantRow[] rows = [Row("Лис", "Обрій")];
        var expected = store.PreviewRogaineTeamImport(race, rows);
        Assert.Equal("Нова команда", rows[0].TeamImportStatus);
        var teamId = ExistingTeam(store, race, open, 2, "Обрій", "Капітан");

        Assert.Contains("змінилися", Assert.Throws<RegistrationException>(() =>
            store.ImportRogaineTeamParticipants(race, rows, expected)).Message);
        Assert.Single(store.GetParticipants(race));
        Assert.Single(Assert.Single(store.GetRogaineTeams(race)).Members);

        var current = store.PreviewRogaineTeamImport(race, rows);
        Assert.Equal(teamId, current.Targets[0]!.TeamId);
        store.ImportRogaineTeamParticipants(race, rows, current);
        Assert.Equal(2, Assert.Single(store.GetRogaineTeams(race)).MemberCount);
    }

    [Fact]
    public void RollsBackParticipantsAndNewTeamsIfMembershipCannotBeSaved()
    {
        var (store, race, open) = CreateRace();
        var existing = ExistingTeam(store, race, open, 2, "Обрій", "Капітан");
        ParticipantRow[] rows = [Row("Коваль", "Нова"), Row("Лис", "Обрій")];
        var expected = store.PreviewRogaineTeamImport(race, rows);
        using (var connection = new SqliteConnection($"Data Source={DatabasePath}"))
        {
            connection.Open();
            using var trigger = connection.CreateCommand();
            trigger.CommandText = $"""
                CREATE TRIGGER reject_imported_member BEFORE INSERT ON rogaine_team_members
                WHEN NEW.team_id = {existing}
                BEGIN SELECT RAISE(ABORT, 'Import failed'); END;
                """;
            trigger.ExecuteNonQuery();
        }
        Assert.Throws<SqliteException>(() => store.ImportRogaineTeamParticipants(race, rows, expected));
        Assert.Single(store.GetParticipants(race));
        Assert.Empty(store.GetClubs(race));
        Assert.Single(Assert.Single(store.GetRogaineTeams(race)).Members);
    }

    private (EventStore Store, long Race, long Open) CreateRace()
    {
        var store = new EventStore(DatabasePath);
        var race = store.AddCompetition("Командний", RaceDate, CompetitionFormat.TeamRogaine);
        var course = store.AddCourse(race, "Дистанція", "41 57");
        var open = store.AddClass(race, "Відкрита", course);
        store.AddClass(race, "Юніори", course);
        return (store, race, open);
    }

    private static long ExistingTeam(EventStore store, long race, long group, int number, string name, string captain)
    {
        store.AddParticipants(race, [new ParticipantRow { FamilyName = captain, GivenName = "Тест", ClassName = "Відкрита" }]);
        var newId = Assert.Single(store.GetParticipants(race), participant => participant.FamilyName == captain).Id;
        return store.SaveRogaineTeam(race, null, number, name, group, [newId]);
    }

    private static ParticipantRow Row(string surname, string team, string group = "Відкрита", string? number = null) =>
        new() { FamilyName = surname, GivenName = "Тест", ClassName = group, ImportTeamName = team, ImportTeamNumber = number, Club = "Меридіан" };

    private static void Click(Window window, string name) =>
        window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task Flush() => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

    public void Dispose() => _directory.Delete(recursive: true);
}
