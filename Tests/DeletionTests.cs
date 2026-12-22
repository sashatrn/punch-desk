using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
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

    private static async Task FlushUi() => await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);

    public void Dispose() => _directory.Delete(recursive: true);
}
