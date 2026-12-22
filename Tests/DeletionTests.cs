using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;
using PunchDesk.Reports;
using PunchDesk.Views;
using Xunit;

namespace PunchDesk.Tests;

public sealed class DeletionTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("punchdesk-deletion-");
    private string DatabasePath => Path.Combine(_directory.FullName, "test.db");
    private static readonly DateTimeOffset Start = new(2027, 4, 17, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ParticipantRemovalRechecksReadoutsAndArchiveRestoresStartsWithoutTakingAnotherOwnersChip()
    {
        var (store, race) = CreateRace();
        var first = AddParticipant(store, race, "Коваль", "8000001");
        var beforeReadout = store.GetParticipantRemoval(race, first.Id);
        var readoutId = store.AddReadout(race, Readout(8000001));
        Assert.Throws<RegistrationException>(() => store.RemoveParticipant(race, beforeReadout));

        var entry = Assert.Single(store.GetStartProtocol(race).Entries);
        store.SetParticipantStart(race, entry, new TimeOnly(10, 1));
        Assert.Single(store.GetResults(race)!.Groups);
        var notifications = new List<long>();
        store.ResultsChanged += notifications.Add;
        store.RemoveParticipant(race, store.GetParticipantRemoval(race, first.Id));
        Assert.Equal([race], notifications);
        Assert.Empty(store.GetResults(race)!.Groups);
        Assert.Empty(store.GetStartProtocol(race).Entries);
        var competition = Assert.Single(store.GetCompetitions());
        var xml = System.Text.Encoding.UTF8.GetString(IofStartList.Create(competition, store.GetStartProtocol(race)));
        Assert.DoesNotContain(first.FamilyName!, xml);

        var reopened = new EventStore(DatabasePath);
        Assert.Equal("8000001", Assert.Single(reopened.GetArchivedParticipants(race)).Chip);
        var second = AddParticipant(reopened, race, "Бондар", "8000001");
        var secondReadoutId = reopened.AddReadout(race, Readout(8000001) with { ReceivedAt = Start.AddHours(1) });
        Assert.Equal(first.Id, reopened.GetReadout(race, readoutId)!.ParticipantId);
        Assert.Equal(second.Id, reopened.GetReadout(race, secondReadoutId)!.ParticipantId);
        Assert.Throws<RegistrationException>(() => reopened.RestoreParticipant(race, first.Id, "8000001"));
        reopened.RestoreParticipant(race, first.Id, "");
        var restored = Assert.Single(reopened.GetStartProtocol(race).Entries, item => item.ParticipantId == first.Id);
        Assert.Equal(new TimeOnly(10, 1), restored.Time);
        Assert.Null(restored.Chip);
        Assert.Empty(reopened.GetArchivedParticipants(race));
    }

    [AvaloniaFact]
    public async Task ParticipantsPageConfirmsDeletionAndRestoresFromArchive()
    {
        var (store, race) = CreateRace();
        var unused = AddParticipant(store, race, "Незареєстрований", "");
        var registered = AddParticipant(store, race, "Коваль", "8000001");
        var readout = store.AddReadout(race, Readout(8000001));
        store.SetReadoutDeleted(race, readout, true);
        var window = new MainWindow(store);
        window.Show();
        try
        {
            var grid = window.FindControl<DataGrid>("ParticipantsGrid")!;
            grid.SelectedItem = ((IEnumerable<ParticipantRow>)grid.ItemsSource!).Single(row => row.Id == unused.Id);
            Click(window, "DeleteParticipantButton");
            Click(Assert.Single(window.OwnedWindows.OfType<ReadoutConfirmationDialog>()), "ConfirmButton");
            await FlushUi();
            Assert.Equal(registered.Id, Assert.Single(store.GetParticipants(race)).Id);
            Assert.Empty(store.GetArchivedParticipants(race));

            grid.SelectedIndex = 0;
            Click(window, "DeleteParticipantButton");
            Click(Assert.Single(window.OwnedWindows.OfType<ReadoutConfirmationDialog>()), "ConfirmButton");
            await FlushUi();
            Assert.Empty(store.GetParticipants(race));
            Assert.True(Assert.Single(store.GetReadouts(race, registered.Id, includeDeleted: true)).IsDeleted);

            Click(window, "ParticipantArchiveButton");
            var archive = Assert.Single(window.OwnedWindows.OfType<ParticipantArchiveDialog>());
            Click(archive, "RestoreButton");
            Assert.Equal("8000001", Assert.Single(store.GetParticipants(race)).Chip);
            archive.Close();
            await FlushUi();
            Assert.Equal(registered.Id, Assert.IsType<ParticipantRow>(grid.SelectedItem).Id);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task GroupDeletionMovesActiveAndArchivedParticipantsToTheSelectedGroup()
    {
        var (store, race) = CreateRace();
        var source = Assert.Single(store.GetClasses(race));
        store.AddClass(race, "Юніори", source.CourseId);
        var active = AddParticipant(store, race, "Бондар", "");
        var archived = AddParticipant(store, race, "Коваль", "8000001");
        var readout = store.AddReadout(race, Readout(8000001));
        store.RemoveParticipant(race, store.GetParticipantRemoval(race, archived.Id));

        var window = new MainWindow(store);
        window.Show();
        try
        {
            Click(window, "ClassesNav");
            await FlushUi();
            var button = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                item => Equals(item.Tag, source) && AutomationProperties.GetName(item) == "Видалити");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var dialog = Assert.Single(window.OwnedWindows.OfType<ReadoutConfirmationDialog>());
            Assert.False(dialog.FindControl<Button>("ConfirmButton")!.IsEnabled);
            dialog.FindControl<ComboBox>("Destination")!.SelectedIndex = 0;
            Click(dialog, "ConfirmButton");
            await FlushUi();

            Assert.Equal("Юніори", Assert.Single(store.GetClasses(race)).Name);
            Assert.Equal("Юніори", Assert.Single(store.GetParticipants(race), row => row.Id == active.Id).ClassName);
            Assert.Equal("Юніори", Assert.Single(store.GetArchivedParticipants(race)).ClassName);
            Assert.Equal(archived.Id, store.GetReadout(race, readout)!.ParticipantId);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void CourseDeletionRechecksReadoutsAndControlsRemainProtectedBySavedPunches()
    {
        var (store, race) = CreateRace();
        var source = Assert.Single(store.GetCourses(race));
        var point = Assert.Single(store.GetControlPoints(race));
        Assert.Equal([source.Name], store.GetControlPointRemoval(race, point.Id).Courses);
        Assert.Throws<RegistrationException>(() => store.DeleteControlPoint(race, point));
        store.AddCourse(race, "Коротка", "32");
        var destination = Assert.Single(store.GetCourses(race), item => item.Id != source.Id);
        var preview = store.GetCourseRemoval(race, source.Id);
        Assert.Single(preview.Groups);
        AddParticipant(store, race, "Коваль", "8000001");
        var readout = store.AddReadout(race, Readout(8000001));
        store.SetReadoutDeleted(race, readout, true);
        Assert.Throws<RegistrationException>(() => store.DeleteCourse(race, preview, destination));
        Assert.Equal(source.Id, Assert.Single(store.GetClasses(race)).CourseId);

        store.UpdateControlPoint(race, new ControlPoint("Окремий КП", 42));
        var unused = Assert.Single(store.GetControlPoints(race), item => item.Code == 42);
        store.DeleteControlPoint(race, unused);
        store.AddReadout(race, Readout(8999999) with { Punches = [new(42, Start)] });
        store.UpdateControlPoint(race, new ControlPoint("Окремий КП", 42));
        var used = Assert.Single(store.GetControlPoints(race), item => item.Code == 42);
        Assert.Equal(1, store.GetControlPointRemoval(race, used.Id).ReadoutCount);
        Assert.Throws<RegistrationException>(() => store.DeleteControlPoint(race, used));

        store.AddCourse(race, "Середня", "33");
        var medium = Assert.Single(store.GetCourses(race), item => item.Name == "Середня");
        store.AddClass(race, "Аматори", medium.Id);
        store.DeleteCourse(race, store.GetCourseRemoval(race, medium.Id), destination);
        Assert.Equal(destination.Id, Assert.Single(store.GetClasses(race), item => item.Name == "Аматори").CourseId);
        Assert.DoesNotContain(store.GetCourses(race), item => item.Id == medium.Id);
    }

    [Fact]
    public void CompetitionTrashRestoresTheWholeEventAndPermanentDeletionLeavesOtherEventsIntact()
    {
        var (store, race) = CreateRace();
        var otherRace = store.AddTestCompetition("Інший старт", DateOnly.FromDateTime(Start.DateTime));
        var participant = AddParticipant(store, race, "Коваль", "8000001");
        var entry = Assert.Single(store.GetStartProtocol(race).Entries);
        store.SaveStartProtocol(store.GetStartProtocol(race), [entry.GroupId], [new(entry.ParticipantId, new TimeOnly(10, 1))], 2,
            minimumGroupIntervalSeconds: 60, groupPriority: [entry.GroupId]);
        store.RememberCompetition(race);
        var simulated = store.StartReadoutSimulation(race, Readout(8000001));
        var real = store.AddReadout(race, Readout(8000001));
        store.RemoveParticipant(race, store.GetParticipantRemoval(race, participant.Id));
        Assert.Throws<RegistrationException>(() => store.PermanentlyDeleteCompetition(race));
        store.SetCompetitionTrashed(race, trashed: true);

        var reopened = new EventStore(DatabasePath);
        Assert.Equal(otherRace, Assert.Single(reopened.GetCompetitions()).Id);
        Assert.Equal(race, Assert.Single(reopened.GetTrashedCompetitions()).Id);
        Assert.Empty(reopened.GetRecentCompetitions());
        Assert.Throws<RegistrationException>(() => reopened.RememberCompetition(race));
        Assert.Throws<RegistrationException>(() => reopened.AddSimulatedReadout(race, simulated.RunId, Readout(8000001)));
        Assert.Throws<RegistrationException>(() => reopened.AddReadout(race, Readout(8000001)));
        Assert.Equal(0, reopened.RollbackSimulatedReadouts(race));
        reopened.SetCompetitionTrashed(race, trashed: false);
        Assert.Equal(race, Assert.Single(reopened.GetRecentCompetitions()).Id);
        Assert.Equal(participant.Id, Assert.Single(reopened.GetArchivedParticipants(race)).Id);
        Assert.Equal(2, reopened.GetReadouts(race).Count);
        Assert.Single(reopened.GetReadoutPunches(race, real));
        reopened.RestoreParticipant(race, participant.Id, "8000001");
        Assert.Equal(new TimeOnly(10, 1), Assert.Single(reopened.GetStartProtocol(race).Entries).Time);

        reopened.SetCompetitionTrashed(race, trashed: true);
        reopened.PermanentlyDeleteCompetition(race);
        Assert.Equal(otherRace, Assert.Single(reopened.GetCompetitions()).Id);
        Assert.Equal(100, reopened.GetParticipants(otherRace).Count);
        reopened.SetCompetitionTrashed(otherRace, trashed: true);
        reopened.PermanentlyDeleteCompetition(otherRace);
        reopened = new EventStore(DatabasePath);
        Assert.Empty(reopened.GetCompetitions());
        Assert.Empty(reopened.GetTrashedCompetitions());
        Assert.Empty(reopened.GetParticipants(race));
        Assert.Empty(reopened.GetCourses(race));
        Assert.Empty(reopened.GetClasses(race));
        Assert.Empty(reopened.GetControlPoints(race));
        Assert.Empty(reopened.GetReadouts(race));
        Assert.True(reopened.AddCompetition("Новий старт", DateOnly.FromDateTime(Start.DateTime)) > otherRace);
        using var connection = new SqliteConnection($"Data Source={DatabasePath}");
        connection.Open();
        using var foreignKeys = connection.CreateCommand();
        foreignKeys.CommandText = "PRAGMA foreign_key_check";
        using var violations = foreignKeys.ExecuteReader();
        Assert.False(violations.Read());
    }

    [AvaloniaFact]
    public async Task CompetitionMenuTrashesTheCurrentEventAndRestoresItFromTheTrash()
    {
        var (store, race) = CreateRace();
        var window = new MainWindow(store);
        window.Show();
        try
        {
            ClickCompetitionMenu(window, "TrashCompetitionMenu", "Видалити поточне змагання…");
            var confirmation = Assert.Single(window.OwnedWindows.OfType<ReadoutConfirmationDialog>());
            Click(confirmation, "ConfirmButton");
            await FlushUi();
            Assert.Equal("Відмітка", window.Title);
            Assert.Empty(store.GetCompetitions());

            ClickCompetitionMenu(window, "CompetitionTrashMenu", "Кошик змагань…");
            var trash = Assert.Single(window.OwnedWindows.OfType<CompetitionTrashDialog>());
            Click(trash, "DeleteButton");
            var permanent = Assert.Single(trash.OwnedWindows.OfType<ReadoutConfirmationDialog>());
            Click(permanent, "CancelButton");
            await FlushUi();
            Assert.Equal(race, Assert.Single(store.GetTrashedCompetitions()).Id);
            Click(trash, "RestoreButton");
            Assert.Equal(race, Assert.Single(store.GetCompetitions()).Id);
            Assert.Empty(store.GetTrashedCompetitions());
            trash.Close();
            await FlushUi();
        }
        finally
        {
            window.Close();
        }
    }

    private (EventStore Store, long Race) CreateRace()
    {
        var store = new EventStore(DatabasePath);
        var race = store.AddCompetition("Весняний старт", new DateOnly(2027, 4, 17));
        store.AddCourse(race, "Довга", "31");
        store.AddClass(race, "Еліта", Assert.Single(store.GetCourses(race)).Id);
        return (store, race);
    }

    private static ParticipantRow AddParticipant(EventStore store, long race, string family, string chip)
    {
        store.AddParticipants(race, [new() { FamilyName = family, GivenName = "Ірина", ClassName = "Еліта", Chip = chip }]);
        return Assert.Single(store.GetParticipants(race), row => row.FamilyName == family);
    }

    private static CardReadoutInput Readout(int chip) => new(chip, Start.AddMinutes(25), Start, Start.AddMinutes(24), [new(31, Start.AddMinutes(6))]);

    private static void Click(Window window, string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void ClickCompetitionMenu(MainWindow window, string control, string header)
    {
        if (NativeMenu.GetMenu(window) is not { } menu)
        {
            window.FindControl<MenuItem>(control)!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            return;
        }

        var competition = Assert.Single(menu.Items.OfType<NativeMenuItem>(), item => item.Header == "Змагання");
        var command = Assert.Single(competition.Menu!.Items.OfType<NativeMenuItem>(), item => item.Header == header);
        Assert.True(command.IsEnabled);
        ((INativeMenuItemExporterEventsImplBridge)command).RaiseClicked();
    }

    private static async Task FlushUi() => await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);

    public void Dispose() => _directory.Delete(recursive: true);
}
