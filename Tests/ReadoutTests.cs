using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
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
            var history = Field<ComboBox>(window, "ParticipantReadoutHistory");
            Assert.True(history.IsVisible);
            Assert.Equal(0, history.SelectedIndex);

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
            search.Text = "8000002";
            var onlyUnlinked = Field<CheckBox>(window, "UnlinkedReadoutsOnly");
            onlyUnlinked.IsChecked = true;
            Assert.Equal("Чип не прив’язано", Field<TextBlock>(details, "OverallStatus").Text);
            Assert.True(Field<Button>(window, "LinkReadoutButton").IsEnabled);

            Click(window, "LinkReadoutButton");
            Assert.True(Field<TextBlock>(window, "ReadoutsEmpty").IsVisible);
            Assert.Equal(readoutId, Assert.Single(store.GetReadouts(competition, participant.Id)).Id);
            onlyUnlinked.IsChecked = false;
            search.Text = "коваль";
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

    private static async Task FlushUi() => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

    public void Dispose() => _directory.Delete(recursive: true);
}
