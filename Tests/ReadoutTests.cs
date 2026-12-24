using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;
using PunchDesk.Views;
using Xunit;

namespace PunchDesk.Tests;

public sealed class ReadoutTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("punchdesk-readouts-");
    private static readonly DateTimeOffset Start = new(2027, 4, 17, 23, 50, 0, TimeSpan.FromHours(3));
    private string DatabasePath => Path.Combine(_directory.FullName, "test.db");

    [Fact]
    public void ComparisonDistinguishesMissingOutOfOrderAndExtraPunches()
    {
        var course = new Course(1, "Довга", "31 42 31 56 45");
        CardPunch[] punches = [new(31, Start), new(56, null), new(42, null), new(31, null), new(99, null)];
        var rows = CourseCheck.Compare(course, punches);

        Assert.Equal([31, 42, 31, 56, 45], rows.Select(row => row.ExpectedCode).OfType<int>());
        Assert.Equal(punches, rows.Where(row => row.Punch is not null).Select(row => row.Punch));
        Assert.Equal([31, 42, 31], rows.Where(row => row.Match == PunchMatch.Matched).Select(row => row.ExpectedCode!.Value));
        Assert.Equal(45, Assert.Single(rows, row => row.Match == PunchMatch.Missing).ExpectedCode);
        Assert.Equal(56, Assert.Single(rows, row => row.Match == PunchMatch.OutOfOrder && row.Punch is not null).Punch!.Code);
        Assert.Equal(99, Assert.Single(rows, row => row.Match == PunchMatch.Extra).Punch!.Code);

        var repeated = CourseCheck.Compare(new Course(2, "Повтори", "31 42 31"), [new(31, null), new(42, null)]);
        Assert.Equal(31, Assert.Single(repeated, row => row.Match == PunchMatch.Missing).ExpectedCode);
    }

    [Fact]
    public void StorePreservesOrderedReadoutsAndLinksByChipWithinTheCompetition()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateCompetition(store);
        var other = CreateCompetition(store);
        var participant = AddParticipant(store, competition, "Коваль", "8000001");
        var otherParticipant = AddParticipant(store, other, "Савчук", "8000001");
        var input = new CardReadoutInput(8000001, Start.AddMinutes(31), Start, Start.AddMinutes(30),
            [new(31, Start.AddMinutes(2)), new(42, null), new(31, Start.AddMinutes(24))]);
        var id = store.AddReadout(competition, input);
        var repeatId = store.AddReadout(competition, input with { ReceivedAt = input.ReceivedAt.ToOffset(TimeSpan.Zero) });
        var unknownId = store.AddReadout(competition, input with { Chip = 8000002 });

        var reopened = new EventStore(DatabasePath);
        Assert.Empty(reopened.GetReadouts(other));
        Assert.Empty(reopened.GetReadoutPunches(other, id));
        Assert.Equal([unknownId, repeatId, id], reopened.GetReadouts(competition).Select(row => row.Id));
        var known = reopened.GetReadouts(competition, participant.Id);
        Assert.Equal([repeatId, id], known.Select(row => row.Id));
        Assert.Equal(input.Start, known[0].Start);
        Assert.Equal(input.Finish, known[0].Finish);
        Assert.Equal(input.Punches, reopened.GetReadoutPunches(competition, id));
        Assert.Null(reopened.GetReadouts(competition)[0].ParticipantId);
        Assert.Throws<RegistrationException>(() => reopened.LinkReadout(competition, unknownId, otherParticipant.Id));

        participant.Chip = "8000002";
        reopened.UpdateParticipant(competition, participant);
        reopened.LinkReadout(competition, unknownId, participant.Id);
        Assert.Equal(3, reopened.GetReadouts(competition, participant.Id).Count);
        Assert.Throws<RegistrationException>(() => reopened.LinkReadout(competition, unknownId, participant.Id));
    }

    [Fact]
    public void FailedPunchInsertDoesNotLeaveAPartialReadout()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateCompetition(store);
        using var connection = new SqliteConnection($"Data Source={DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER reject_punch BEFORE INSERT ON card_punches WHEN NEW.position = 2
            BEGIN SELECT RAISE(ABORT, 'Test punch rejected'); END;
            """;
        command.ExecuteNonQuery();

        Assert.Throws<SqliteException>(() => store.AddReadout(competition,
            new CardReadoutInput(8000001, Start, null, null, [new(31, Start), new(42, null)])));
        Assert.Empty(store.GetReadouts(competition));
        command.CommandText = "SELECT COUNT(*) FROM card_punches";
        Assert.Equal(0L, command.ExecuteScalar());
    }

    [Fact]
    public void LegacyEntriesStayUnmarkedAndNewReadoutsCaptureRentalStatus()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateCompetition(store);
        var participant = AddParticipant(store, competition, "Коваль", "8000001");
        var input = new CardReadoutInput(8000001, Start, null, null, []);
        store.AddReadout(competition, input);
        using (var connection = new SqliteConnection($"Data Source={DatabasePath}"))
        {
            connection.Open();
            connection.CreateCollation("UNICODE_NOCASE", StringComparer.OrdinalIgnoreCase.Compare);
            using var command = connection.CreateCommand();
            command.CommandText = """
                ALTER TABLE participants DROP COLUMN chip_rented;
                ALTER TABLE card_readouts DROP COLUMN chip_rented;
                """;
            command.ExecuteNonQuery();
        }

        store = new EventStore(DatabasePath);
        participant = Assert.Single(store.GetParticipants(competition));
        Assert.False(participant.IsChipRented);
        Assert.False(Assert.Single(store.GetReadouts(competition)).IsChipRented);
        participant.IsChipRented = true;
        store.UpdateParticipant(competition, participant);
        Assert.True(store.RecordReadout(competition, input with { ReceivedAt = Start.AddMinutes(1) }).IsChipRented);
        participant.IsChipRented = false;
        store.UpdateParticipant(competition, participant);
        Assert.Equal([true, false], store.GetReadouts(competition).Select(row => row.IsChipRented));
    }

    [AvaloniaFact]
    public async Task ParticipantHistoryAndJournalShowTheSameTimingAndComparison()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateCompetition(store);
        AddParticipant(store, competition, "Коваль", "8000001");
        AddParticipant(store, competition, "Савчук", "");
        store.AddReadout(competition, new CardReadoutInput(8000001, Start, null, Start, [new(31, Start)]));
        store.AddReadout(competition, new CardReadoutInput(8000001, Start.AddMinutes(25), Start, Start.AddMinutes(23),
            [new(31, null), new(99, null), new(42, null), new(31, null)]));
        var window = new MainWindow(store);
        window.Show();
        try
        {
            var participants = Field<DataGrid>(window, "ParticipantsGrid");
            participants.SelectedIndex = 0;
            var toggle = Field<ToggleButton>(window, "ParticipantReadoutToggle");
            Assert.False(toggle.IsChecked);
            Assert.False(Field<Border>(window, "ParticipantReadoutPanel").IsVisible);

            await FlushUi();
            var togglePoint = toggle.TranslatePoint(new Point(toggle.Bounds.Width / 2, toggle.Bounds.Height / 2), window)!.Value;
            window.MouseDown(togglePoint, MouseButton.Left);
            window.MouseUp(togglePoint, MouseButton.Left);
            await FlushUi();
            Assert.True(toggle.IsChecked);
            Assert.True(Field<Border>(window, "ParticipantReadoutPanel").IsVisible);
            var history = Field<ComboBox>(window, "ParticipantReadoutHistory");
            Assert.True(history.IsVisible);
            Assert.Equal(0, history.SelectedIndex);
            Assert.All(history.Items.OfType<ReadoutListRow>(), row => Assert.DoesNotContain("№", row.HistoryLabel));

            var details = Field<ReadoutDetails>(window, "ParticipantReadoutDetails");
            Assert.Equal("Дистанцію пройдено", Field<TextBlock>(details, "OverallStatus").Text);
            Assert.Equal("23:50:00", Field<TextBlock>(details, "StartTime").Text);
            Assert.Equal("00:13:00", Field<TextBlock>(details, "FinishTime").Text);
            Assert.Equal("00:23:00", Field<TextBlock>(details, "ElapsedTime").Text);

            history.SelectedIndex = 1;
            Assert.Equal("Неповна зчитка", Field<TextBlock>(details, "OverallStatus").Text);
            Assert.Contains("Пропущено КП", Field<TextBlock>(details, "ReadoutIssues").Text);
            Assert.Equal("—", Field<TextBlock>(details, "ElapsedTime").Text);

            participants.SelectedIndex = 1;
            Assert.Equal("Немає зчитування", Field<TextBlock>(details, "OverallStatus").Text);
            Assert.False(history.IsVisible);
            Click(window, "ReadoutsNav");
            await FlushUi();
            var journal = Field<ReadoutDetails>(window, "JournalReadoutDetails");
            Assert.Equal("Дистанцію пройдено", Field<TextBlock>(journal, "OverallStatus").Text);
            Assert.Equal("00:23:00", Field<TextBlock>(journal, "ElapsedTime").Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadoutDetailsCanBeResizedAndCollapsedWithoutLosingSelection(bool journal)
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateCompetition(store);
        AddParticipant(store, competition, "Коваль", "8000001");
        store.AddReadout(competition,
            new CardReadoutInput(8000001, Start, Start, Start.AddMinutes(20), [new(31, Start.AddMinutes(4)), new(42, Start.AddMinutes(9))]));
        var window = new MainWindow(store);
        window.Show();
        try
        {
            Click(window, journal ? "ReadoutsNav" : "ParticipantsNav");
            await FlushUi();
            var prefix = journal ? "Journal" : "Participant";
            var table = Field<DataGrid>(window, journal ? "ReadoutsGrid" : "ParticipantsGrid");
            table.SelectedIndex = 0;
            var panel = Field<Border>(window, $"{prefix}ReadoutPanel");
            var splitter = Field<GridSplitter>(window, $"{prefix}ReadoutSplitter");
            var toggle = Field<ToggleButton>(window, $"{prefix}ReadoutToggle");
            if (!journal)
                toggle.IsChecked = true;
            await FlushUi();

            Assert.True(panel.IsVisible);
            Assert.True(splitter.IsVisible);
            var initialPanelWidth = panel.Bounds.Width;
            var initialTableWidth = table.Bounds.Width;
            var selected = table.SelectedItem;
            var handle = splitter.TranslatePoint(new Point(splitter.Bounds.Width / 2, splitter.Bounds.Height / 2), window)!.Value;
            var end = handle - new Vector(48, 0);
            window.MouseMove(handle);
            window.MouseDown(handle, MouseButton.Left);
            window.MouseMove(handle - new Vector(24, 0), RawInputModifiers.LeftMouseButton);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            await FlushUi();
            Assert.InRange(panel.Bounds.Width - initialPanelWidth, 40, 56);
            Assert.InRange(initialTableWidth - table.Bounds.Width, 40, 56);

            var draggedWidth = panel.Bounds.Width;
            Assert.True(splitter.Focus());
            window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            await FlushUi();
            Assert.InRange(draggedWidth - panel.Bounds.Width, 14, 18);

            var adjustedWidth = panel.Bounds.Width;
            var adjustedTableWidth = table.Bounds.Width;
            var togglePoint = toggle.TranslatePoint(new Point(toggle.Bounds.Width / 2, toggle.Bounds.Height / 2), window)!.Value;
            window.MouseDown(togglePoint, MouseButton.Left);
            window.MouseUp(togglePoint, MouseButton.Left);
            await FlushUi();
            Assert.False(panel.IsVisible);
            Assert.False(splitter.IsVisible);
            Assert.True(table.Bounds.Width >= adjustedTableWidth + adjustedWidth);
            Assert.Same(selected, table.SelectedItem);

            if (journal)
            {
                Click(window, "ParticipantsNav");
                Click(window, "ReadoutsNav");
                await FlushUi();
                Assert.False(panel.IsVisible);
            }

            window.MouseDown(togglePoint, MouseButton.Left);
            window.MouseUp(togglePoint, MouseButton.Left);
            await FlushUi();
            Assert.True(panel.IsVisible);
            Assert.True(splitter.IsVisible);
            Assert.InRange(panel.Bounds.Width, adjustedWidth - 2, adjustedWidth + 2);
            Assert.Equal(0, table.SelectedIndex);

            window.Width = window.MinWidth;
            await FlushUi();
            Assert.True(panel.Bounds.Width >= 279);
            Assert.True(table.Bounds.Width >= 298);
            Assert.InRange(panel.TranslatePoint(new Point(panel.Bounds.Width, 0), window)!.Value.X, 0, window.Bounds.Width);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task JournalFiltersAndLinksAnInitiallyUnknownChip()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateCompetition(store);
        var readoutId = store.AddReadout(competition,
            new CardReadoutInput(8000002, Start, Start, Start.AddMinutes(12), [new(31, null), new(31, null)]));
        var participant = AddParticipant(store, competition, "Коваль", "8000002");
        var window = new MainWindow(store);
        window.Show();
        try
        {
            Click(window, "ReadoutsNav");
            await FlushUi();
            Assert.True(Field<Grid>(window, "ReadoutsPage").IsVisible);
            var details = Field<ReadoutDetails>(window, "JournalReadoutDetails");
            var search = Field<TextBox>(window, "ReadoutSearch");
            search.Text = "123";
            await FlushUi();
            Assert.True(Field<TextBlock>(window, "ReadoutsEmpty").IsVisible);
            Assert.Equal("Змініть пошук або фільтри, щоб побачити потрібну зчитку.",
                Field<TextBlock>(details, "OverallStatus").Text);
            search.Text = "8000002";
            var onlyUnlinked = Field<CheckBox>(window, "UnlinkedReadoutsOnly");
            onlyUnlinked.IsChecked = true;
            Assert.Equal("Чип не прив’язано", Field<TextBlock>(details, "OverallStatus").Text);
            Assert.True(Field<Button>(window, "LinkReadoutButton").IsEnabled);

            Click(window, "LinkReadoutButton");
            Assert.True(Field<TextBlock>(window, "ReadoutsEmpty").IsVisible);
            Assert.Equal(readoutId, Assert.Single(store.GetReadouts(competition, participant.Id)).Id);
            onlyUnlinked.IsChecked = false;
            search.Text = "ІРИНА  коваль";
            Assert.Equal(readoutId, Assert.IsType<ReadoutListRow>(Field<DataGrid>(window, "ReadoutsGrid").SelectedItem).Readout.Id);
            search.Text = "коваль  00002";
            await FlushUi();
            Assert.Equal("Помилки на дистанції", Field<TextBlock>(details, "OverallStatus").Text);
            Assert.Contains("Пропущено КП 42", Field<TextBlock>(details, "ReadoutIssues").Text);
            Assert.False(Field<StackPanel>(window, "LinkReadoutPanel").IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task JournalConfirmsDeletionShowsDeletedReadoutsAndRestoresTheLatestResult()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateCompetition(store);
        var participant = AddParticipant(store, competition, "Коваль", "8000001");
        var input = new CardReadoutInput(8000001, Start.AddMinutes(20), Start, Start.AddMinutes(19),
            [new(31, null), new(42, null), new(31, null)]);
        var earlier = store.AddReadout(competition, input);
        var latest = store.AddReadout(competition, input with { ReceivedAt = input.ReceivedAt.AddMinutes(1), Punches = [new(31, null)] });
        var window = new MainWindow(store);
        window.Show();
        try
        {
            Click(window, "ReadoutsNav");
            await FlushUi();
            var journal = Field<DataGrid>(window, "ReadoutsGrid");
            var showDeleted = Field<CheckBox>(window, "ShowDeletedReadouts");
            var action = Field<Button>(window, "ChangeReadoutStateButton");
            Assert.False(showDeleted.IsChecked);
            Assert.Equal(latest, Assert.IsType<ReadoutListRow>(journal.SelectedItem).Readout.Id);
            Assert.Equal(ReadoutStatus.CourseError, CurrentResult().Status);

            Click(window, "ChangeReadoutStateButton");
            Click(Assert.Single(window.OwnedWindows.OfType<ReadoutConfirmationDialog>()), "CancelButton");
            await FlushUi();
            Assert.Equal(2, Rows().Count());

            Click(window, "ChangeReadoutStateButton");
            Click(Assert.Single(window.OwnedWindows.OfType<ReadoutConfirmationDialog>()), "ConfirmButton");
            await FlushUi();
            Assert.Equal(earlier, Assert.Single(Rows()).Readout.Id);
            Assert.Equal(earlier, Assert.Single(store.GetReadouts(competition, participant.Id)).Id);
            Assert.Equal(ReadoutStatus.Ok, CurrentResult().Status);

            showDeleted.IsChecked = true;
            await FlushUi();
            journal.SelectedItem = Assert.Single(Rows(), row => row.Readout.IsDeleted);
            await FlushUi();
            var deletedRow = JournalRow(latest);
            Assert.True(deletedRow.Opacity < JournalRow(earlier).Opacity);
            Assert.All(CellText(latest), text => Assert.Contains(text.TextDecorations!,
                decoration => decoration.Location == TextDecorationLocation.Strikethrough));
            Assert.DoesNotContain(deletedRow.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "Видалено");
            Assert.Equal("Відновити зчитку", action.Content);
            Assert.Equal(latest, Assert.IsType<ReadoutListRow>(journal.SelectedItem).Readout.Id);
            Click(window, "ChangeReadoutStateButton");
            await FlushUi();
            Assert.Equal(latest, Assert.IsType<ReadoutListRow>(journal.SelectedItem).Readout.Id);
            Assert.All(Rows(), row => Assert.False(row.Readout.IsDeleted));
            Assert.Equal(JournalRow(earlier).Opacity, JournalRow(latest).Opacity);
            Assert.All(CellText(latest), text => Assert.True(text.TextDecorations is null or { Count: 0 }));
            Assert.Equal(ReadoutStatus.CourseError, CurrentResult().Status);
            showDeleted.IsChecked = false;
            Assert.Equal(2, Rows().Count());

            IEnumerable<ReadoutListRow> Rows() => journal.ItemsSource!.Cast<ReadoutListRow>();
            DataGridRow JournalRow(long id) => Assert.Single(journal.GetVisualDescendants().OfType<DataGridRow>(),
                row => (row.DataContext as ReadoutListRow)?.Readout.Id == id);
            TextBlock[] CellText(long id)
            {
                var cells = JournalRow(id).GetVisualDescendants().OfType<TextBlock>().ToArray();
                Assert.Contains(cells, text => text.Text == "8000001");
                Assert.Contains(cells, text => text.Text == "Реальне");
                return cells;
            }
            IndividualResult CurrentResult() => Assert.Single(Assert.Single(store.GetResults(competition)!.Groups).Rows);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void ExistingReadoutsCanBeDeletedAndRestoredAfterReopenWithoutLosingTheirPunches()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateCompetition(store);
        var participant = AddParticipant(store, competition, "Коваль", "8000001");
        var input = new CardReadoutInput(8000001, Start, null, null, [new(31, Start)]);
        var linked = store.AddReadout(competition, input);
        var unknown = store.AddReadout(competition, input with { Chip = 8000002 });
        using (var connection = new SqliteConnection($"Data Source={DatabasePath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE card_readouts DROP COLUMN is_deleted";
            command.ExecuteNonQuery();
        }

        store = new EventStore(DatabasePath);
        Assert.Equal(2, store.GetReadouts(competition).Count);
        Assert.All(store.GetReadouts(competition), readout => Assert.False(readout.IsDeleted));
        store.SetReadoutDeleted(competition, linked, deleted: true);
        store.SetReadoutDeleted(competition, unknown, deleted: true);
        store = new EventStore(DatabasePath);
        Assert.Empty(store.GetReadouts(competition));
        Assert.Empty(store.GetResults(competition)!.Groups);
        Assert.False(store.HasLatestChipReadout(competition, participant.Id, input.Chip));
        Assert.Throws<RegistrationException>(() => store.AssignReadoutChip(competition, unknown, participant.Id, input.Chip));
        Assert.All(store.GetReadouts(competition, includeDeleted: true), readout => Assert.True(readout.IsDeleted));
        Assert.Equal(input.Punches, store.GetReadoutPunches(competition, linked));

        store.SetReadoutDeleted(competition, linked, deleted: false);
        var restored = Assert.Single(store.GetReadouts(competition, participant.Id));
        Assert.Equal(linked, restored.Id);
        Assert.False(restored.IsDeleted);
        Assert.True(store.HasLatestChipReadout(competition, participant.Id, input.Chip));
        Assert.Equal(input.Punches, store.GetReadoutPunches(competition, restored.Id));
    }

    [AvaloniaFact]
    public async Task JournalSearchesParticipantsAndRequiresConfirmationToReplaceAChip()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateCompetition(store);
        var participant = AddParticipant(store, competition, "Коваль", "8000001");
        AddParticipant(store, competition, "Савчук", "");
        var input = new CardReadoutInput(8000001, Start.AddMinutes(20), Start, Start.AddMinutes(19),
            [new(31, null), new(42, null), new(31, null)]);
        var oldId = store.AddReadout(competition, input);
        var readoutId = store.AddReadout(competition, input with { Chip = 8000002 });
        var window = new MainWindow(store);
        window.Show();
        try
        {
            Click(window, "ReadoutsNav");
            await FlushUi();
            Click(window, "LinkReadoutButton");
            var picker = Assert.Single(window.OwnedWindows.OfType<ReadoutParticipantPickerDialog>());
            var list = Field<ListBox>(picker, "ParticipantPicker");
            Assert.False(Field<Button>(picker, "ConfirmLinkButton").IsEnabled);
            Field<TextBox>(picker, "PickerSearch").Text = "коваль";
            await FlushUi();
            Assert.Equal(participant.Id, Assert.IsType<ParticipantRow>(Assert.Single(list.Items)).Id);
            list.SelectedIndex = 0;
            Assert.Contains("Замінити чип 8000001 на 8000002", Field<TextBlock>(picker, "ReplacementHint").Text);
            Assert.Equal("Замінити чип і прив’язати", Field<Button>(picker, "ConfirmLinkButton").Content);
            Click(picker, "CancelLinkButton");
            await FlushUi();
            Assert.Equal(oldId, Assert.Single(store.GetReadouts(competition, participant.Id)).Id);
            Assert.Contains(store.GetParticipants(competition), row => row.Id == participant.Id && row.Chip == "8000001");

            Click(window, "LinkReadoutButton");
            picker = Assert.Single(window.OwnedWindows.OfType<ReadoutParticipantPickerDialog>());
            list = Field<ListBox>(picker, "ParticipantPicker");
            list.SelectedIndex = 0;
            Click(picker, "ConfirmLinkButton");
            await FlushUi();

            Assert.Equal("8000002", Assert.Single(store.GetParticipants(competition), row => row.Id == participant.Id).Chip);
            Assert.Equal([readoutId, oldId], store.GetReadouts(competition, participant.Id).Select(row => row.Id));
            Assert.False(Field<StackPanel>(window, "LinkReadoutPanel").IsVisible);
            var details = Field<ReadoutDetails>(window, "JournalReadoutDetails");
            Assert.Equal("Дистанцію пройдено", Field<TextBlock>(details, "OverallStatus").Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task JournalSwapsBothChipNumbersAndOnlyTheConfirmedReadouts(int otherReadoutCount)
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateCompetition(store);
        var firstOwner = AddParticipant(store, competition, "Коваль", "8000001");
        var other = AddParticipant(store, competition, "Савчук", "8000002");
        var input = new CardReadoutInput(8000001, Start, Start, Start.AddMinutes(19), [new(31, Start)]);
        var firstId = store.AddReadout(competition, input);
        var otherIds = Enumerable.Range(1, otherReadoutCount).Select(minutes => store.AddReadout(competition,
            input with { Chip = 8000002, ReceivedAt = Start.AddMinutes(minutes) })).ToArray();
        var window = new MainWindow(store);
        window.Show();
        try
        {
            Click(window, "ReadoutsNav");
            await FlushUi();
            var journal = Field<DataGrid>(window, "ReadoutsGrid");
            journal.SelectedItem = Assert.Single(journal.ItemsSource!.Cast<ReadoutListRow>(), row => row.Readout.Id == firstId);
            await FlushUi();
            Assert.True(Field<Button>(window, "SwapReadoutChipsButton").IsVisible);

            async Task<ReadoutChipSwapDialog> OpenConfirmation()
            {
                Click(window, "SwapReadoutChipsButton");
                var picker = Assert.Single(window.OwnedWindows.OfType<ReadoutParticipantPickerDialog>());
                var people = Field<ListBox>(picker, "ParticipantPicker");
                Assert.Equal(other.Id, Assert.IsType<ParticipantRow>(Assert.Single(people.Items)).Id);
                people.SelectedIndex = 0;
                Click(picker, "ConfirmLinkButton");
                await FlushUi();
                return Assert.Single(window.OwnedWindows.OfType<ReadoutChipSwapDialog>());
            }

            var confirm = await OpenConfirmation();
            Assert.Contains("8000001 → 8000002", Field<TextBlock>(confirm, "SwapSummary").Text);
            Click(confirm, "CancelSwapButton");
            await FlushUi();
            Assert.Equal(["8000001", "8000002"], store.GetParticipants(competition).Select(row => row.Chip));

            confirm = await OpenConfirmation();
            var choices = Field<ComboBox>(confirm, "OtherReadoutPicker");
            Assert.Equal(otherReadoutCount > 0, choices.IsVisible);
            if (otherReadoutCount > 1)
            {
                Assert.False(Field<Button>(confirm, "ConfirmSwapButton").IsEnabled);
                choices.SelectedItem = Assert.Single(choices.Items.OfType<ChipSwapReadoutOption>(), option => option.Id == otherIds[0]);
            }
            Assert.True(Field<Button>(confirm, "ConfirmSwapButton").IsEnabled);
            Click(confirm, "ConfirmSwapButton");
            await FlushUi();

            Assert.Equal(["8000002", "8000001"], store.GetParticipants(competition).Select(row => row.Chip));
            var readouts = store.GetReadouts(competition);
            Assert.Equal(other.Id, Assert.Single(readouts, row => row.Id == firstId).ParticipantId);
            Assert.Equal(input.Punches, store.GetReadoutPunches(competition, firstId));
            if (otherReadoutCount > 0)
                Assert.Equal(firstOwner.Id, Assert.Single(readouts, row => row.Id == otherIds[0]).ParticipantId);
            if (otherReadoutCount > 1)
                Assert.Equal(other.Id, Assert.Single(readouts, row => row.Id == otherIds[1]).ParticipantId);
            if (otherReadoutCount == 0)
            {
                var later = store.AddReadout(competition, input with { Chip = 8000002 });
                Assert.Equal(later, Assert.Single(store.GetReadouts(competition, firstOwner.Id)).Id);
            }
            Assert.Equal(other.Id, Assert.IsType<ReadoutListRow>(journal.SelectedItem).Readout.ParticipantId);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void ChipSwapRejectsAnOutdatedPreviewWithoutMovingEitherChipOrReadout()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateCompetition(store);
        var firstOwner = AddParticipant(store, competition, "Коваль", "8000001");
        var other = AddParticipant(store, competition, "Савчук", "8000002");
        var input = new CardReadoutInput(8000001, Start, null, null, []);
        var firstId = store.AddReadout(competition, input);
        var first = Assert.Single(store.GetReadouts(competition));
        var secondId = store.AddReadout(competition, input with { Chip = 8000002 });

        Assert.Throws<RegistrationException>(() => store.SwapReadoutChips(competition, first, other, [], null));
        Assert.Equal(firstId, Assert.Single(store.GetReadouts(competition, firstOwner.Id)).Id);
        store.SetReadoutDeleted(competition, firstId, deleted: true);
        var notifications = new List<long>();
        store.ResultsChanged += notifications.Add;
        Assert.Throws<RegistrationException>(() => store.SwapReadoutChips(competition, first, other, [secondId], secondId));
        Assert.Equal(["8000001", "8000002"], store.GetParticipants(competition).Select(row => row.Chip));
        Assert.Equal(secondId, Assert.Single(store.GetReadouts(competition, other.Id)).Id);
        Assert.Empty(notifications);
    }

    [AvaloniaFact]
    public async Task JournalCreatesAParticipantWithTheReadoutChipAndShowsTheResult()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateCompetition(store);
        var readoutId = store.AddReadout(competition,
            new CardReadoutInput(8000002, Start.AddMinutes(12), Start, Start.AddMinutes(12),
                [new(31, null), new(42, null), new(31, null)]));
        var window = new MainWindow(store);
        window.Show();
        try
        {
            Click(window, "ReadoutsNav");
            await FlushUi();
            Assert.False(Field<Button>(window, "LinkReadoutButton").IsEnabled);
            Click(window, "AddReadoutParticipantButton");
            var dialog = Assert.Single(window.OwnedWindows.OfType<ParticipantDialog>());
            var chip = Field<TextBox>(dialog, "ChipInput");
            Assert.Equal("8000002", chip.Text);
            Assert.True(chip.IsReadOnly);
            Assert.True(Field<CheckBox>(dialog, "RentedChipInput").IsChecked);
            Assert.False(Field<Button>(dialog, "ScanChipButton").IsVisible);
            Field<TextBox>(dialog, "FamilyInput").Text = "Савчук";
            Field<TextBox>(dialog, "GivenInput").Text = "Олена";
            Click(dialog, "SaveParticipantButton");
            await FlushUi();

            var participant = Assert.Single(store.GetParticipants(competition));
            Assert.Equal("8000002", participant.Chip);
            var linked = Assert.Single(store.GetReadouts(competition, participant.Id));
            Assert.Equal(readoutId, linked.Id);
            Assert.True(linked.IsChipRented);
            Assert.False(Field<StackPanel>(window, "LinkReadoutPanel").IsVisible);
            var details = Field<ReadoutDetails>(window, "JournalReadoutDetails");
            Assert.Equal("Дистанцію пройдено", Field<TextBlock>(details, "OverallStatus").Text);
            Assert.Equal(1, Assert.Single(Assert.Single(store.GetResults(competition)!.Groups).Rows).Place);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void ReadoutRegistrationRollsBackBothKindsOfChangesWhenLinkingFails()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateCompetition(store);
        var participant = AddParticipant(store, competition, "Коваль", "8000001");
        var readoutId = store.AddReadout(competition, new CardReadoutInput(8000002, Start, null, null, []));
        var newcomer = new ParticipantRow { FamilyName = "Савчук", GivenName = "Олена", ClassName = "Ж21" };

        Assert.Throws<RegistrationException>(() => store.AssignReadoutChip(competition, readoutId, participant.Id, null));
        using var connection = new SqliteConnection($"Data Source={DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER reject_readout_link BEFORE UPDATE OF participant_id ON card_readouts
            BEGIN SELECT RAISE(ABORT, 'Test readout link rejected'); END;
            """;
        command.ExecuteNonQuery();
        var notifications = new List<long>();
        store.ResultsChanged += notifications.Add;
        Assert.Throws<SqliteException>(() => store.AssignReadoutChip(competition, readoutId, participant.Id, 8000001));
        Assert.Throws<SqliteException>(() => store.AddParticipantForReadout(competition, readoutId, newcomer));
        Assert.Empty(notifications);
        Assert.Equal("8000001", Assert.Single(store.GetParticipants(competition)).Chip);
        Assert.Null(Assert.Single(store.GetReadouts(competition)).ParticipantId);
    }

    [Fact]
    public void ScannedChipTransferRechecksBothOwnersAndRequiresANewReadoutAfterEachHandoff()
    {
        const int chip = 8000001;
        var store = new EventStore(DatabasePath);
        var competition = CreateCompetition(store);
        var first = AddParticipant(store, competition, "Коваль", "8000001");
        var next = AddParticipant(store, competition, "Савчук", "8000002");
        var input = new CardReadoutInput(chip, Start, null, null, []);
        var readout = store.AddReadout(competition, input);

        Assert.Throws<RegistrationException>(() => store.AssignScannedChip(competition, next.Id, 8000002, chip));
        Assert.Throws<RegistrationException>(() => store.AssignScannedChip(competition, next.Id, 8000002, chip, next.Id));
        Assert.Throws<RegistrationException>(() => store.AssignScannedChip(competition, next.Id, null, chip, first.Id));
        Assert.Equal(["8000001", "8000002"], store.GetParticipants(competition).Select(row => row.Chip));

        store.AssignScannedChip(competition, next.Id, 8000002, chip, first.Id);
        Assert.Equal(readout, Assert.Single(store.GetReadouts(competition, first.Id)).Id);
        Assert.Throws<RegistrationException>(() => store.AssignScannedChip(competition, first.Id, null, chip, next.Id));
        var nextReadout = store.AddReadout(competition, input);
        store.AssignScannedChip(competition, first.Id, null, chip, next.Id);

        store.SetReadoutDeleted(competition, nextReadout, deleted: true);
        Assert.Throws<RegistrationException>(() => store.AssignScannedChip(competition, next.Id, null, chip, first.Id));
        Assert.Equal(["8000001", ""], store.GetParticipants(competition).Select(row => row.Chip));
    }

    [Fact]
    public void SimulatorCanInsertOneUnknownChipForEachFortyAssignedChips()
    {
        var participants = Enumerable.Range(1, 80)
            .Select(chip => new ParticipantRow { Chip = chip.ToString(), ClassName = "Ж21" }).ToArray();
        var samples = ReadoutSimulation.CreateSamples([new Course(1, "Середня", "31 42 31")],
            [new RaceClass(1, "Ж21", 1, "Середня")], participants, new EveryFortieth());
        var order = samples.ToArray();

        Assert.Equal(Enumerable.Range(1, 80), order.Where(sample => !sample.UseUnregisteredChip).Select(sample => sample.Chip));
        Assert.Equal([40, 81], order.Select((sample, index) => (sample, index))
            .Where(entry => entry.sample.UseUnregisteredChip).Select(entry => entry.index));
        Assert.All(order.Where(sample => sample.UseUnregisteredChip), sample => Assert.Equal([31, 42, 31], sample.Controls));
    }

    [Fact]
    public void SimulatedUnknownChipsAvoidAssignedAndPreviouslyReadNumbersAtWriteTime()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateCompetition(store);
        var other = CreateCompetition(store);
        AddParticipant(store, other, "Коваль", "8900001");
        var participant = AddParticipant(store, competition, "Савчук", "8900002");
        var input = new CardReadoutInput(8_900_001, Start, Start, Start.AddMinutes(15), [new(31, Start)]);

        var (runId, firstId) = store.StartReadoutSimulation(competition, input, useUnregisteredChip: true);
        AddParticipant(store, competition, "Лисенко", "8900004");
        var secondId = store.AddSimulatedReadout(competition, runId, input, useUnregisteredChip: true);
        var realId = store.AddReadout(competition, input with { Chip = 8_900_002 });

        var unknown = store.GetReadouts(competition).Where(readout => readout.SimulationRunId == runId).OrderBy(readout => readout.Id).ToArray();
        Assert.Equal([firstId, secondId], unknown.Select(readout => readout.Id));
        Assert.Equal([8_900_003, 8_900_005], unknown.Select(readout => readout.Chip));
        Assert.All(unknown, readout => Assert.Null(readout.ParticipantId));
        Assert.Equal(2, store.RollbackSimulatedReadouts(competition));
        Assert.Equal(realId, Assert.Single(store.GetReadouts(competition, participant.Id)).Id);
    }

    [Fact]
    public void RollbackAfterReopenDeletesOnlySimulatedReadoutsFromTheSelectedCompetition()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateCompetition(store);
        var other = CreateCompetition(store);
        var participant = AddParticipant(store, competition, "Коваль", "8000001");
        var input = new CardReadoutInput(8000001, Start, Start.AddMinutes(-15), Start, [new(31, Start)]);
        var (runId, simulatedId) = store.StartReadoutSimulation(competition, input);
        store.AddSimulatedReadout(competition, runId, input);
        var realId = store.AddReadout(competition, input);
        var (otherRun, otherId) = store.StartReadoutSimulation(other, input);
        Assert.Throws<RegistrationException>(() => store.AddSimulatedReadout(other, runId, input));

        var reopened = new EventStore(DatabasePath);
        Assert.Equal(2, reopened.GetReadouts(competition, participant.Id).Count(row => row.SimulationRunId == runId));
        Assert.Equal(2, reopened.RollbackSimulatedReadouts(competition));
        Assert.Equal(0, reopened.RollbackSimulatedReadouts(competition));
        var remaining = Assert.Single(reopened.GetReadouts(competition, participant.Id));
        Assert.Equal(realId, remaining.Id);
        Assert.Null(remaining.SimulationRunId);
        Assert.Equal(input.Punches, reopened.GetReadoutPunches(competition, realId));
        Assert.Equal(otherRun, Assert.Single(reopened.GetReadouts(other)).SimulationRunId);
        Assert.Equal(input.Punches, reopened.GetReadoutPunches(other, otherId));
        Assert.Throws<RegistrationException>(() => store.AddSimulatedReadout(competition, runId, input));
        Assert.Throws<RegistrationException>(() => store.StartReadoutSimulation(competition, input));

        using var connection = new SqliteConnection($"Data Source={DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM card_punches WHERE readout_id = $readout";
        command.Parameters.AddWithValue("$readout", simulatedId);
        Assert.Equal(0L, command.ExecuteScalar());
    }

    [Fact]
    public async Task CompetingSimulationStartsAreSerializedWithTheFirstReadout()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateCompetition(store);
        var otherStore = new EventStore(DatabasePath);
        var input = new CardReadoutInput(8000001, Start, null, null, [new(31, Start)]);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<Exception?> StartWith(EventStore candidate) => Task.Run(async () =>
        {
            await ready.Task;
            return Record.Exception(() => { candidate.StartReadoutSimulation(competition, input); });
        });
        var first = StartWith(store);
        var second = StartWith(otherStore);
        ready.SetResult();
        var outcomes = await Task.WhenAll(first, second);
        Assert.Single(outcomes, result => result is null);
        Assert.IsType<RegistrationException>(Assert.Single(outcomes.OfType<Exception>()));

        var readout = Assert.Single(store.GetReadouts(competition));
        Assert.NotNull(readout.SimulationRunId);
        Assert.Equal(1, store.RollbackSimulatedReadouts(competition));
        var (newRun, _) = store.StartReadoutSimulation(competition, input);
        Assert.NotEqual(readout.SimulationRunId, newRun);
        Assert.Throws<RegistrationException>(() => store.AddSimulatedReadout(competition, readout.SimulationRunId.Value, input));
    }

    [Fact]
    public void ExistingReadoutsStayRealWhenSimulationStorageIsAdded()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateCompetition(store);
        var realId = store.AddReadout(competition, new CardReadoutInput(8000001, Start, null, null, [new(31, Start)]));
        using (var connection = new SqliteConnection($"Data Source={DatabasePath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE simulated_readouts";
            command.ExecuteNonQuery();
        }

        var upgraded = new EventStore(DatabasePath);
        Assert.Equal(0, upgraded.RollbackSimulatedReadouts(competition));
        var real = Assert.Single(upgraded.GetReadouts(competition));
        Assert.Equal(realId, real.Id);
        Assert.Null(real.SimulationRunId);
    }

    [AvaloniaFact]
    public async Task TestingMenuStopsAndResumesTheSameSimulationForAnEmptyRegularCompetition()
    {
        var store = new EventStore(DatabasePath);
        var competition = store.AddCompetition("Порожнє змагання", DateOnly.FromDateTime(Start.DateTime));
        var window = new MainWindow(store);
        window.Show();
        try
        {
            Assert.False(Field<Grid>(window, "ReadoutsPage").IsVisible);
            Assert.True(TestingCommandEnabled(window, "Запустити симуляцію"));
            Assert.False(TestingCommandEnabled(window, "Зупинити симуляцію"));
            var startOrResume = TestingCommand(window, "Запустити симуляцію");
            Assert.Equal(3, TestingCommands(window).Count());
            ClickTestingCommand(window, "Запустити симуляцію");
            var first = Assert.Single(store.GetReadouts(competition));
            Assert.NotNull(first.SimulationRunId);
            Assert.Null(first.ParticipantId);
            Assert.NotEmpty(store.GetReadoutPunches(competition, first.Id));
            Assert.True(Field<Grid>(window, "ReadoutsPage").IsVisible);
            Assert.True(TestingCommandEnabled(window, "Зупинити симуляцію"));
            Assert.True(Field<TextBlock>(window, "SimulationStatus").IsVisible);
            await FlushUi();
            Assert.Contains("Тестове", Field<TextBlock>(Field<ReadoutDetails>(window, "JournalReadoutDetails"), "ReadoutCaption").Text);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (store.GetReadouts(competition).Count < 2)
                await Task.Delay(25, timeout.Token);
            ClickTestingCommand(window, "Зупинити симуляцію");
            var beforeResume = store.GetReadouts(competition).OrderBy(row => row.Id).ToArray();
            await Task.Delay(TimeSpan.FromMilliseconds(1100));
            Assert.Equal(beforeResume.Length, store.GetReadouts(competition).Count);
            Assert.False(TestingCommandEnabled(window, "Зупинити симуляцію"));
            Assert.Same(startOrResume, TestingCommand(window, "Продовжити симуляцію"));
            Assert.Equal(3, TestingCommands(window).Count());
            Assert.True(TestingCommandEnabled(window, "Продовжити симуляцію"));
            Assert.Contains("Симуляцію зупинено", Field<TextBlock>(window, "SimulationStatus").Text);

            Click(window, "CoursesNav");
            ClickTestingCommand(window, "Продовжити симуляцію");
            Assert.True(Field<Grid>(window, "ReadoutsPage").IsVisible);
            Assert.Same(startOrResume, TestingCommand(window, "Запустити симуляцію"));
            Assert.False(TestingCommandEnabled(window, "Запустити симуляцію"));

            using var resumeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            while (store.GetReadouts(competition).Count < 5)
                await Task.Delay(25, resumeTimeout.Token);
            var completed = store.GetReadouts(competition).OrderBy(row => row.Id).ToArray();
            Assert.Equal(beforeResume.Select(row => row.Id), completed.Take(beforeResume.Length).Select(row => row.Id));
            Assert.All(completed, row => Assert.Equal(first.SimulationRunId, row.SimulationRunId));
            Assert.Equal(Enumerable.Range(8_900_001, 5), completed.Select(row => row.Chip));
            Assert.False(TestingCommandEnabled(window, "Зупинити симуляцію"));
            Assert.False(TestingCommandEnabled(window, "Запустити симуляцію"));
            Assert.False(Field<TextBlock>(window, "SimulationStatus").IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task RollbackClearsThePausedSimulation()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateCompetition(store);
        var window = new MainWindow(store);
        window.Show();
        try
        {
            ClickTestingCommand(window, "Запустити симуляцію");
            ClickTestingCommand(window, "Зупинити симуляцію");
            Assert.True(TestingCommandEnabled(window, "Продовжити симуляцію"));
            var startOrResume = TestingCommand(window, "Продовжити симуляцію");
            ClickTestingCommand(window, "Відкотити тестові зчитування…");
            Click(Assert.Single(window.OwnedWindows.OfType<ReadoutConfirmationDialog>()), "ConfirmButton");
            await FlushUi();

            Assert.Empty(store.GetReadouts(competition));
            Assert.Same(startOrResume, TestingCommand(window, "Запустити симуляцію"));
            Assert.True(TestingCommandEnabled(window, "Запустити симуляцію"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void TestingMenuRefreshesAfterAnotherWindowRollsBackThePausedRun()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateCompetition(store);
        var otherStore = new EventStore(DatabasePath);
        var window = new MainWindow(store);
        window.Show();
        try
        {
            ClickTestingCommand(window, "Запустити симуляцію");
            ClickTestingCommand(window, "Зупинити симуляцію");
            Assert.True(TestingCommandEnabled(window, "Продовжити симуляцію"));
            var startOrResume = TestingCommand(window, "Продовжити симуляцію");

            Assert.Equal(1, otherStore.RollbackSimulatedReadouts(competition));
            OpenTestingMenu(window);
            Assert.Same(startOrResume, TestingCommand(window, "Запустити симуляцію"));
            Assert.False(TestingCommandEnabled(window, "Відкотити тестові зчитування…"));
            Assert.True(TestingCommandEnabled(window, "Запустити симуляцію"));
            Assert.True(Field<TextBlock>(window, "ReadoutsEmpty").IsVisible);

            otherStore.AddReadout(competition, new CardReadoutInput(8000001, Start, null, null, [new(31, Start)]));
            OpenTestingMenu(window);
            Assert.False(TestingCommandEnabled(window, "Запустити симуляцію"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task TestingMenuRollsBackConfirmedTestReadoutsWithoutOpeningTheJournal()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateCompetition(store);
        AddParticipant(store, competition, "Коваль", "8000001");
        var window = new MainWindow(store);
        window.Show();
        try
        {
            ClickTestingCommand(window, "Запустити симуляцію");
            var simulated = Assert.Single(store.GetReadouts(competition));
            Assert.NotNull(simulated.SimulationRunId);
            Assert.NotNull(simulated.ParticipantId);
            Assert.Equal([31, 42, 31], store.GetReadoutPunches(competition, simulated.Id).Select(punch => punch.Code));
            var realId = store.AddReadout(competition, new CardReadoutInput(8000001, Start, null, null, [new(31, Start)]));
            window.Close();
            window = new MainWindow(new EventStore(DatabasePath));
            window.Show();
            Assert.False(Field<Grid>(window, "ReadoutsPage").IsVisible);
            Assert.False(TestingCommandEnabled(window, "Запустити симуляцію"));

            ClickTestingCommand(window, "Відкотити тестові зчитування…");
            Click(Assert.Single(window.OwnedWindows.OfType<ReadoutConfirmationDialog>()), "CancelButton");
            await FlushUi();
            Assert.Equal(2, store.GetReadouts(competition).Count);

            ClickTestingCommand(window, "Відкотити тестові зчитування…");
            Click(Assert.Single(window.OwnedWindows.OfType<ReadoutConfirmationDialog>()), "ConfirmButton");
            await FlushUi();
            Assert.Equal(realId, Assert.Single(store.GetReadouts(competition)).Id);
            Assert.False(TestingCommandEnabled(window, "Відкотити тестові зчитування…"));
            Assert.False(Field<Grid>(window, "ReadoutsPage").IsVisible);

            Click(window, "ReadoutsNav");
            Field<TextBox>(window, "ReadoutSearch").Text = "чип якого немає";
            await FlushUi();
            Assert.True(Field<TextBlock>(window, "ReadoutsEmpty").IsVisible);
            Assert.False(TestingCommandEnabled(window, "Запустити симуляцію"));
        }
        finally
        {
            window.Close();
        }
    }

    private static long CreateCompetition(EventStore store)
    {
        var competition = store.AddCompetition("Тестовий старт", new DateOnly(2027, 4, 17));
        store.AddCourse(competition, "Середня", "31 42 31");
        store.AddClass(competition, "Ж21", Assert.Single(store.GetCourses(competition)).Id);
        return competition;
    }

    private static ParticipantRow AddParticipant(EventStore store, long competition, string name, string chip)
    {
        store.AddParticipants(competition, [new ParticipantRow { FamilyName = name, GivenName = "Ірина", ClassName = "Ж21", Chip = chip }]);
        return Assert.Single(store.GetParticipants(competition), participant => participant.FamilyName == name);
    }

    private static T Field<T>(Control parent, string name) where T : Control =>
        Assert.IsType<T>(parent.FindControl<T>(name));

    private static void Click(Window window, string name) =>
        Field<Button>(window, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static AvaloniaObject TestingMenu(Window window)
    {
        if (NativeMenu.GetMenu(window) is { } nativeMenu)
            return Assert.Single(nativeMenu.Items.OfType<NativeMenuItem>(), item => item.Header == "Тестування");

        var menuBar = Assert.IsType<Menu>(Field<Border>(window, "CompetitionMenuBar").Child);
        return Assert.Single(menuBar.Items.OfType<MenuItem>(), item => Equals(item.Header, "Тестування"));
    }

    private static IEnumerable<AvaloniaObject> TestingCommands(Window window)
    {
        var menu = TestingMenu(window);
        return menu is NativeMenuItem native
            ? native.Menu!.Items.Where(item => item is NativeMenuItem and not NativeMenuItemSeparator)
            : Assert.IsType<MenuItem>(menu).Items.OfType<MenuItem>();
    }

    private static AvaloniaObject TestingCommand(Window window, string header) =>
        Assert.Single(TestingCommands(window), item => item switch
        {
            NativeMenuItem native => native.Header == header,
            MenuItem inWindow => Equals(inWindow.Header, header),
            _ => false
        });

    private static void OpenTestingMenu(MainWindow window)
    {
        var menu = TestingMenu(window);
        if (menu is NativeMenuItem)
            window.RefreshTestingMenu();
        else
            Assert.IsType<MenuItem>(menu).RaiseEvent(new RoutedEventArgs(MenuItem.SubmenuOpenedEvent));
    }

    private static bool TestingCommandEnabled(Window window, string header) => TestingCommand(window, header) switch
    {
        NativeMenuItem item => item.IsEnabled,
        MenuItem item => item.IsEnabled,
        _ => false
    };

    private static void ClickTestingCommand(Window window, string header)
    {
        Assert.True(TestingCommandEnabled(window, header));
        if (TestingCommand(window, header) is INativeMenuItemExporterEventsImplBridge native)
            native.RaiseClicked();
        else
            Assert.IsType<MenuItem>(TestingCommand(window, header)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    private static async Task FlushUi() => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

    private sealed class EveryFortieth : Random
    {
        private int _calls;

        public override int Next(int maxValue)
        {
            Assert.Equal(40, maxValue);
            return ++_calls % 40 == 0 ? 0 : 1;
        }
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
