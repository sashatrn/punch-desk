using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;
using PunchDesk.Views;
using Xunit;

namespace PunchDesk.Tests;

public sealed class ClubTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("punchdesk-clubs-");
    private string DatabasePath => Path.Combine(_directory.FullName, "test.db");
    private static readonly DateOnly RaceDate = new(2027, 4, 17);

    [Fact]
    public void MigratesLegacyNamesOnceWithoutLosingArchivedParticipantsOrMixingCompetitions()
    {
        var store = new EventStore(DatabasePath);
        var current = CreateRace(store, "Дводенка");
        var other = CreateRace(store, "Інші змагання");
        store.AddParticipants(current, [Row("Коваль", "101"), Row("Лис", "102"), Row("Бондар", "103")]);
        store.AddParticipants(other, [Row("Шевченко", "201")]);
        var start = new DateTimeOffset(2027, 4, 17, 10, 0, 0, TimeSpan.Zero);
        var readoutId = store.AddReadout(current, Readout(102, start));
        var archived = store.GetParticipants(current)[1];
        store.RemoveParticipant(current, store.GetParticipantRemoval(current, archived.Id));

        using (var connection = new SqliteConnection($"Data Source={DatabasePath}"))
        {
            connection.Open();
            connection.CreateCollation("UNICODE_NOCASE", StringComparer.OrdinalIgnoreCase.Compare);
            using var legacy = connection.CreateCommand();
            legacy.CommandText = """
                DROP INDEX participants_by_club;
                ALTER TABLE participants DROP COLUMN club_id;
                DROP TABLE clubs;
                DROP TABLE club_id_sequence;
                ALTER TABLE participants ADD COLUMN club TEXT NOT NULL DEFAULT '';
                UPDATE participants SET club = CASE family_name
                    WHEN 'Коваль' THEN char(9) || 'Лісова варта' || char(160)
                    WHEN 'Лис' THEN 'лісова варта'
                    WHEN 'Шевченко' THEN 'ЛІСОВА ВАРТА'
                    ELSE char(9)
                END;
                """;
            legacy.ExecuteNonQuery();
        }

        store = new EventStore(DatabasePath);
        var club = Assert.Single(store.GetClubs(current));
        Assert.Equal("Лісова варта", club.Name);
        Assert.Equal(1, club.ParticipantCount);
        Assert.Equal(club.Id, Assert.Single(store.GetArchivedParticipants(current)).ClubId);
        Assert.Equal(club.Id, store.GetParticipants(current)[0].ClubId);
        Assert.Null(store.GetParticipants(current)[1].ClubId);
        Assert.Equal("", store.GetParticipants(current)[1].Club);
        var otherClub = Assert.Single(store.GetClubs(other));
        Assert.NotEqual(club.Id, otherClub.Id);
        Assert.Equal("ЛІСОВА ВАРТА", otherClub.Name);
        Assert.Equal(club, Assert.Single(new EventStore(DatabasePath).GetClubs(current)));
        Assert.Equal(readoutId, Assert.Single(store.GetReadouts(current)).Id);

        store.SetCompetitionTrashed(other, trashed: true);
        store.PermanentlyDeleteCompetition(other);
        Assert.Empty(store.GetClubs(other));
        Assert.Equal(club, Assert.Single(store.GetClubs(current)));
    }

    [Fact]
    public void ExcelReusesExistingClubsAndCreatesNewOnesOnlyWhenTheBatchIsSaved()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateRace(store, "Дводенка");
        var existingId = store.SaveClub(competition, null, "Обрій");
        var table = ClipboardTable.Parse("""
            Прізвище	Ім’я	Група	Клуб	Чип
            Коваль	Ірина	Еліта	 обрій 	101
            Лис	Ірина	Еліта	Стежка	102
            Бондар	Ірина	Еліта	стежка	103
            Шевченко	Ірина	Еліта		104
            """);
        var rows = table.CreateRows([0, 1, 2, 3, 4], table.HasHeader);

        store.ValidateParticipants(competition, rows);
        Assert.Equal(existingId, Assert.Single(store.GetClubs(competition)).Id);
        rows[2].Chip = "102";
        Assert.Throws<RegistrationException>(() => store.AddParticipants(competition, rows));
        Assert.Single(store.GetClubs(competition));
        Assert.Empty(store.GetParticipants(competition));

        rows[2].Chip = "103";
        store.AddParticipants(competition, rows);
        var participants = store.GetParticipants(competition);
        Assert.Equal(["Обрій", "Стежка", "Стежка", ""], participants.Select(row => row.Club));
        Assert.Equal(existingId, participants[0].ClubId);
        Assert.Equal(participants[1].ClubId, participants[2].ClubId);
        Assert.Null(participants[3].ClubId);

        var other = CreateRace(store, "Інший старт");
        var outside = Row("Гнатюк", "201");
        outside.ClubId = existingId;
        Assert.Throws<RegistrationException>(() => store.AddParticipants(other, [outside]));
    }

    [Fact]
    public void RenamedClubAppearsInEntrantsAndResultsAcrossAllStages()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateRace(store, "Дводенка");
        var clubId = store.SaveClub(competition, null, "Ліс");
        var staleParticipant = Row("Коваль", "101");
        staleParticipant.ClubId = clubId;
        store.AddParticipants(competition, [staleParticipant]);
        staleParticipant = Assert.Single(store.GetParticipants(competition));
        var second = store.ForStage(store.AddStage(competition, "День 2", RaceDate.AddDays(1)));
        second.AddCourse(competition, "На завтра", "31");
        var group = Assert.Single(second.GetClasses(competition));
        second.UpdateClass(competition, group.Id, group.Name, Assert.Single(second.GetCourses(competition)).Id);
        var start = new DateTimeOffset(2027, 4, 17, 10, 0, 0, TimeSpan.Zero);
        store.AddReadout(competition, Readout(101, start));
        second.AddReadout(competition, Readout(101, start.AddDays(1)));

        var changes = new List<long>();
        store.ResultsChanged += OnResultsChanged;
        void OnResultsChanged(long id) => changes.Add(id);

        second.SaveClub(competition, clubId, "Лісова варта");
        Assert.Equal(competition, Assert.Single(changes));
        Assert.Equal("Лісова варта", Assert.Single(store.GetParticipants(competition)).Club);
        Assert.Equal("Лісова варта", Assert.Single(store.GetStartProtocol(competition).Entries).Club);
        Assert.Equal("Лісова варта", Assert.Single(second.GetStartProtocol(competition).Entries).Club);
        Assert.Equal("Лісова варта", Assert.Single(Assert.Single(second.GetResults(competition)!.Groups).Rows).Club);
        Assert.Equal("Лісова варта", Assert.Single(Assert.Single(store.GetOverallResults(competition)!.Groups).Rows).Club);

        staleParticipant.GivenName = "Марія";
        second.UpdateParticipant(competition, staleParticipant);
        Assert.Equal("Лісова варта", Assert.Single(store.GetClubs(competition)).Name);
        Assert.Throws<RegistrationException>(() => store.SaveClub(competition, null, "лісова варта"));

        staleParticipant.Club = "";
        store.UpdateParticipant(competition, staleParticipant);
        Assert.Null(Assert.Single(store.GetParticipants(competition)).ClubId);
        Assert.Equal(0, Assert.Single(store.GetClubs(competition)).ParticipantCount);
    }

    [AvaloniaFact]
    public async Task ClubDirectoryAndParticipantFormCreateSelectAndClearClubs()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateRace(store, "Дводенка");
        var window = new MainWindow(store);
        window.Show();
        try
        {
            Click(window, "ClubsNav");
            Assert.True(Field<Grid>(window, "ClubsPage").IsVisible);
            Click(window, "AddClubButton");
            var clubDialog = Assert.Single(window.OwnedWindows.OfType<ClubDialog>());
            Field<TextBox>(clubDialog, "NameInput").Text = "Компас";
            Click(clubDialog, "SaveClubButton");
            await FlushUi();
            var compass = Assert.IsType<Club>(Field<DataGrid>(window, "ClubsGrid").SelectedItem);

            Click(window, "ParticipantsNav");
            Click(window, "AddParticipantButton");
            var participantDialog = Assert.Single(window.OwnedWindows.OfType<ParticipantDialog>());
            FillName(participantDialog);
            var clubPicker = Field<ComboBox>(participantDialog, "ClubInput");
            clubPicker.SelectedItem = Assert.Single(clubPicker.Items);
            await FlushUi();
            Click(participantDialog, "SaveParticipantButton");
            await FlushUi();
            Assert.Equal(compass.Id, Assert.Single(store.GetParticipants(competition)).ClubId);

            Click(window, "AddParticipantButton");
            participantDialog = Assert.Single(window.OwnedWindows.OfType<ParticipantDialog>());
            FillName(participantDialog);
            clubPicker = Field<ComboBox>(participantDialog, "ClubInput");
            await FlushUi();
            var editable = Assert.Single(clubPicker.GetVisualDescendants().OfType<TextBox>());
            editable.Focus();
            editable.Text = "Меридіан";
            Field<Button>(participantDialog, "SaveParticipantButton").Focus();
            await FlushUi();
            Assert.True(Field<TextBlock>(participantDialog, "NewClubHint").IsVisible);
            Assert.Single(store.GetClubs(competition));
            Click(participantDialog, "SaveParticipantButton");
            await FlushUi();
            var everyone = store.GetParticipants(competition);
            Assert.Equal(["Компас", "Меридіан"], everyone.Select(row => row.Club));

            var participantsGrid = Field<DataGrid>(window, "ParticipantsGrid");
            participantsGrid.SelectedItem = Assert.IsAssignableFrom<IEnumerable<ParticipantRow>>(participantsGrid.ItemsSource).Last();
            Click(window, "EditParticipantButton");
            participantDialog = Assert.Single(window.OwnedWindows.OfType<ParticipantDialog>());
            clubPicker = Field<ComboBox>(participantDialog, "ClubInput");
            await FlushUi();
            Assert.Equal("Меридіан", clubPicker.Text);
            editable = Assert.Single(clubPicker.GetVisualDescendants().OfType<TextBox>());
            editable.Focus();
            editable.Text = "";
            Field<Button>(participantDialog, "SaveParticipantButton").Focus();
            await FlushUi();
            Click(participantDialog, "SaveParticipantButton");
            await FlushUi();
            Assert.Null(store.GetParticipants(competition)[1].ClubId);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void ClubDeletionUpdatesActiveAndArchivedParticipantsAndPreservesTheirReadouts()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateRace(store, "Дводенка");
        var active = Row("Коваль", "101");
        var archived = Row("Лис", "102");
        active.Club = archived.Club = "Компас";
        store.AddParticipants(competition, [active, archived]);
        var start = new DateTimeOffset(2027, 4, 17, 10, 0, 0, TimeSpan.Zero);
        var activeReadout = store.AddReadout(competition, Readout(101, start));
        var archivedReadout = store.AddReadout(competition, Readout(102, start));
        var archivedId = store.GetParticipants(competition)[1].Id;
        store.RemoveParticipant(competition, store.GetParticipantRemoval(competition, archivedId));
        var source = Assert.Single(store.GetClubs(competition));
        var destinationId = store.SaveClub(competition, null, "Меридіан");
        var destination = Assert.Single(store.GetClubs(competition), club => club.Id == destinationId);
        var preview = store.GetClubRemoval(competition, source.Id);
        Assert.Equal(1, preview.Club.ParticipantCount);
        Assert.Equal(1, preview.ArchivedParticipants);

        var snapshots = new List<string>();
        store.ResultsChanged += eventId =>
            snapshots.Add(Assert.Single(Assert.Single(store.GetResults(eventId)!.Groups).Rows).Club);

        store.DeleteClub(competition, preview, destination);
        Assert.Equal(destinationId, Assert.Single(store.GetParticipants(competition)).ClubId);
        Assert.Equal(destinationId, Assert.Single(store.GetArchivedParticipants(competition)).ClubId);
        Assert.Equal("Меридіан", Assert.Single(store.GetStartProtocol(competition).Entries).Club);
        Assert.Equal([activeReadout, archivedReadout], store.GetReadouts(competition).Select(readout => readout.Id).Order());

        store.DeleteClub(competition, store.GetClubRemoval(competition, destinationId), destination: null);
        Assert.Empty(store.GetClubs(competition));
        Assert.Null(Assert.Single(store.GetArchivedParticipants(competition)).ClubId);
        Assert.Null(Assert.Single(store.GetParticipants(competition)).ClubId);
        Assert.Equal(["Меридіан", ""], snapshots);
        Assert.Equal([activeReadout, archivedReadout], store.GetReadouts(competition).Select(readout => readout.Id).Order());
    }

    [Fact]
    public void DeletionRechecksChoicesAndRetiredClubIdsCannotBeReassigned()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateRace(store, "Дводенка");
        var other = CreateRace(store, "Інший старт");
        var otherId = store.SaveClub(other, null, "Стежка");
        var clubId = store.SaveClub(competition, null, "Компас");
        var beforeRegistration = store.GetClubRemoval(competition, clubId);
        var participant = Row("Коваль", "101");
        participant.ClubId = clubId;
        store.AddParticipants(competition, [participant]);

        Assert.Throws<RegistrationException>(() => store.DeleteClub(competition, beforeRegistration, destination: null));
        var current = store.GetClubRemoval(competition, clubId);
        var outside = Assert.Single(store.GetClubs(other));
        Assert.Throws<RegistrationException>(() => store.DeleteClub(competition, current, outside));
        Assert.Throws<RegistrationException>(() => store.DeleteClub(competition, current, current.Club));
        Assert.Equal(clubId, Assert.Single(store.GetParticipants(competition)).ClubId);
        Assert.Equal(otherId, Assert.Single(store.GetClubs(other)).Id);

        store.DeleteClub(competition, current, destination: null);
        store = new EventStore(DatabasePath);
        var excelRow = Row("Лис", "102");
        excelRow.Club = "Меридіан";
        store.AddParticipants(competition, [excelRow]);
        Assert.NotEqual(clubId, Assert.Single(store.GetClubs(competition)).Id);
        var stale = Row("Кравчук", "103");
        stale.ClubId = clubId;
        Assert.Throws<RegistrationException>(() => store.AddParticipants(competition, [stale]));
        Assert.Equal(2, store.GetParticipants(competition).Count);
    }

    [AvaloniaFact]
    public async Task ClubDirectoryRequiresConfirmationAndOffersTransferOrLeavingParticipantsWithoutAClub()
    {
        var store = new EventStore(DatabasePath);
        var competition = CreateRace(store, "Дводенка");
        var member = Row("Коваль", "101");
        member.Club = "Компас";
        store.AddParticipants(competition, [member]);
        var emptyId = store.SaveClub(competition, null, "Обрій");
        var targetId = store.SaveClub(competition, null, "Меридіан");
        var window = new MainWindow(store);
        window.Show();
        try
        {
            Click(window, "ClubsNav");
            var grid = Field<DataGrid>(window, "ClubsGrid");
            grid.SelectedItem = store.GetClubs(competition).Single(club => club.Id == emptyId);
            Click(window, "DeleteClubButton");
            var confirmation = Assert.Single(window.OwnedWindows.OfType<ReadoutConfirmationDialog>());
            Assert.False(Field<ComboBox>(confirmation, "Destination").IsVisible);
            Click(confirmation, "CancelButton");
            await FlushUi();
            Assert.Equal(3, store.GetClubs(competition).Count);

            Click(window, "DeleteClubButton");
            Click(Assert.Single(window.OwnedWindows.OfType<ReadoutConfirmationDialog>()), "ConfirmButton");
            await FlushUi();
            Assert.Equal(2, store.GetClubs(competition).Count);

            grid.SelectedItem = store.GetClubs(competition).Single(club => club.Name == "Компас");
            Click(window, "DeleteClubButton");
            confirmation = Assert.Single(window.OwnedWindows.OfType<ReadoutConfirmationDialog>());
            var destination = Field<ComboBox>(confirmation, "Destination");
            Assert.False(Field<Button>(confirmation, "ConfirmButton").IsEnabled);
            Assert.Equal(["Залишити без клубу", "Перенести до «Меридіан»"], destination.Items.Cast<string>());
            destination.SelectedIndex = 1;
            Click(confirmation, "ConfirmButton");
            await FlushUi();
            Assert.Equal(targetId, Assert.Single(store.GetParticipants(competition)).ClubId);
            Assert.Equal(1, Assert.IsType<Club>(grid.SelectedItem).ParticipantCount);

            Click(window, "DeleteClubButton");
            confirmation = Assert.Single(window.OwnedWindows.OfType<ReadoutConfirmationDialog>());
            destination = Field<ComboBox>(confirmation, "Destination");
            Assert.Equal("Залишити без клубу", Assert.Single(destination.Items));
            destination.SelectedIndex = 0;
            Click(confirmation, "ConfirmButton");
            await FlushUi();
            Assert.Empty(store.GetClubs(competition));
            Assert.Null(Assert.Single(store.GetParticipants(competition)).ClubId);
            Assert.False(Field<Button>(window, "DeleteClubButton").IsEnabled);
        }
        finally
        {
            window.Close();
        }
    }

    private static long CreateRace(EventStore store, string name)
    {
        var competition = store.AddCompetition(name, RaceDate);
        store.AddCourse(competition, "Довга", "31");
        store.AddClass(competition, "Еліта", Assert.Single(store.GetCourses(competition)).Id);
        return competition;
    }

    private static ParticipantRow Row(string name, string chip) =>
        new() { FamilyName = name, GivenName = "Ірина", ClassName = "Еліта", Chip = chip };

    private static CardReadoutInput Readout(int chip, DateTimeOffset start) =>
        new(chip, start.AddMinutes(2), start, start.AddMinutes(1), [new(31, start.AddSeconds(15))]);

    private static void FillName(ParticipantDialog dialog)
    {
        Field<TextBox>(dialog, "FamilyInput").Text = "Коваль";
        Field<TextBox>(dialog, "GivenInput").Text = "Ірина";
    }

    private static T Field<T>(Window window, string name) where T : Control => window.FindControl<T>(name)!;

    private static void Click(Window window, string name) =>
        Field<Button>(window, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task FlushUi() => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

    public void Dispose() => _directory.Delete(recursive: true);
}
