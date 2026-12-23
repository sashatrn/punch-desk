using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PunchDesk.Data;
using PunchDesk.Views;
using Xunit;

namespace PunchDesk.Tests;

public sealed class TeamRogaineTests : IDisposable
{
    private static readonly DateOnly RaceDate = new(2027, 4, 17);
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("punchdesk-team-rogaine-");
    private EventStore OpenStore() => new(Path.Combine(_directory.FullName, "test.db"));

    [Fact]
    public void TeamFormatKeepsItsStartGroupAndTeamSizesAcrossReopen()
    {
        var store = OpenStore();
        var individual = store.AddCompetition("Індивідуальний", RaceDate, isRogaine: true);
        var race = store.AddCompetition("Командний", RaceDate, CompetitionFormat.TeamRogaine);
        var course = store.AddCourse(race, "Спільні КП", "31 42");
        var group = store.AddClass(race, "Відкрита", course);
        var ids = AddRoster(store, race, "Відкрита", 20);
        var start = new TimeOnly(10, 15, 23);

        Assert.False(store.GetCompetitions().Single(item => item.Id == individual).IsTeamRogaine);
        Assert.Null(store.GetTeamRogaineStart(race));
        Assert.Throws<RegistrationException>(() => store.SetTeamRogaineStart(individual, start));
        Assert.Throws<RegistrationException>(() => store.AddStage(race, "Другий етап", RaceDate.AddDays(1)));
        Assert.Throws<RegistrationException>(() => store.SaveRogaineTeam(race, null, 1, "Порожня", group, []));

        store.SetTeamRogaineStart(race, start);
        store.SaveRogaineTeam(race, null, 7, "Один", group, [ids[0]]);
        store.SaveRogaineTeam(race, null, 8, "Велика", group, ids[1..]);
        store.RememberCompetition(race);

        store = OpenStore();
        var reopened = Assert.Single(store.GetRecentCompetitions());
        Assert.True(reopened.IsTeamRogaine);
        Assert.NotNull(reopened.Rogaine);
        Assert.Equal(start, store.GetTeamRogaineStart(race));
        var teams = store.GetRogaineTeams(race);
        Assert.Equal([7, 8], teams.Select(item => item.Number));
        Assert.Equal([1, 19], teams.Select(item => item.MemberCount));
        Assert.All(teams, item => Assert.Equal((group, "Відкрита", "Спільні КП"), (item.ClassId, item.ClassName, item.CourseName)));
        Assert.Null(store.GetResults(race));
    }

    [Fact]
    public void MembershipUpdatesAreAtomicAndRemovalProtectsDependencies()
    {
        var store = OpenStore();
        var race = store.AddCompetition("Командний", RaceDate, CompetitionFormat.TeamRogaine);
        var group = store.AddClass(race, "Група", store.AddCourse(race, "Дистанція", "31"));
        var ids = AddRoster(store, race, "Група", 4);
        var first = store.SaveRogaineTeam(race, null, 1, "Компас", group, [ids[0]]);
        var second = store.SaveRogaineTeam(race, null, 2, "Обрій", group, [ids[1], ids[2]]);
        var oldRoster = Assert.Single(store.GetRogaineTeams(race), item => item.Id == first).Members;

        Assert.Throws<RegistrationException>(() => store.SaveRogaineTeam(race, first, 3, "Інша", group, [ids[3], ids[1]]));
        Assert.Throws<RegistrationException>(() => store.SaveRogaineTeam(race, first, 2, "Інша", group, [ids[3]]));
        Assert.Throws<RegistrationException>(() => store.SaveRogaineTeam(race, first, 3, "Інша", group, [ids[3], ids[3]]));
        Assert.Throws<RegistrationException>(() => store.SaveRogaineTeam(race, first, 3, "Інша", group, [long.MaxValue]));
        var unchanged = Assert.Single(store.GetRogaineTeams(race), item => item.Id == first);
        Assert.Equal(1, unchanged.Number);
        Assert.Equal("Компас", unchanged.Name);
        Assert.Equal(oldRoster, unchanged.Members);
        Assert.Throws<RegistrationException>(() => store.GetParticipantRemoval(race, ids[0]));
        Assert.Throws<RegistrationException>(() => store.GetClassRemoval(race, group));

        store.DeleteRogaineTeam(race, second);
        store.SaveRogaineTeam(race, first, 1, "Компас", group, [ids[1]]);
        Assert.Equal(ids[1], Assert.Single(Assert.Single(store.GetRogaineTeams(race)).Members).ParticipantId);
        store.RemoveParticipant(race, store.GetParticipantRemoval(race, ids[0]));
        store.SetCompetitionTrashed(race, true);
        Assert.True(Assert.Single(store.GetTrashedCompetitions()).IsTeamRogaine);
        store.PermanentlyDeleteCompetition(race);
        Assert.Empty(store.GetTrashedCompetitions());
        Assert.Empty(store.GetRogaineTeams(race));
    }

    [AvaloniaFact]
    public async Task CreatesTeamFormatAndSavesStartAndFilteredSelectionInTheDesktopUi()
    {
        var store = OpenStore();
        var launcher = new MainWindow(store);
        launcher.Show();
        long race;
        try
        {
            Assert.False(launcher.FindControl<Button>("TeamRogaineNav")!.IsVisible);
            var creation = new CompetitionDialog(store);
            var pending = creation.ShowDialog<long?>(launcher);
            creation.FindControl<TextBox>("NameInput")!.Text = "Весняний рогейн";
            var formats = creation.FindControl<ComboBox>("CompetitionFormat")!;
            formats.SelectedItem = Assert.Single(formats.Items.OfType<ComboBoxItem>(), item => Equals(item.Content, "Командний рогейн"));
            var save = creation.FindControl<StackPanel>("FormatPanel")!;
            Assert.True(save.IsVisible);
            var createButton = Assert.Single(creation.GetVisualDescendants().OfType<Button>(), button => button.IsDefault);
            createButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            race = (await pending)!.Value;
        }
        finally
        {
            launcher.Close();
        }

        store.AddClass(race, "Відкрита", store.AddCourse(race, "КП", "41 51"));
        AddRoster(store, race, "Відкрита", 3);
        var window = new MainWindow(store);
        window.Show();
        try
        {
            Assert.True(window.FindControl<Button>("TeamRogaineNav")!.IsVisible);
            Assert.False(window.FindControl<Button>("StartProtocolNav")!.IsVisible);
            Assert.False(window.FindControl<MenuItem>("OpenLiveResultsMenu")!.IsEnabled);
            Click(window, "TeamRogaineNav");
            window.FindControl<TextBox>("TeamRogaineStart")!.Text = "9:45";
            Click(window, "SaveTeamRogaineStartButton");
            Assert.Equal(new TimeOnly(9, 45), store.GetTeamRogaineStart(race));

            Click(window, "AddRogaineTeamButton");
            var editor = Assert.Single(window.OwnedWindows.OfType<RogaineTeamDialog>());
            editor.FindControl<TextBox>("TeamName")!.Text = "Компас";
            Click(editor, "SaveTeamButton");
            Assert.True(editor.FindControl<TextBlock>("Error")!.IsVisible);
            var search = editor.FindControl<TextBox>("MemberSearch")!;
            var members = editor.FindControl<ListBox>("MemberPicker")!;
            search.Text = "1001";
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Single(members.Items.Cast<RogaineMemberChoice>()).IsSelected = true;
            search.Text = "1002";
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Single(members.Items.Cast<RogaineMemberChoice>()).IsSelected = true;
            Click(editor, "SaveTeamButton");
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var team = Assert.IsType<RogaineTeam>(window.FindControl<DataGrid>("RogaineTeamsGrid")!.SelectedItem);
            Assert.Equal("Компас", team.Name);
            Assert.Equal(2, Assert.Single(store.GetRogaineTeams(race)).MemberCount);

            Click(window, "EditRogaineTeamButton");
            var edit = Assert.Single(window.OwnedWindows.OfType<RogaineTeamDialog>());
            var choices = edit.FindControl<ListBox>("MemberPicker")!.Items.Cast<RogaineMemberChoice>().ToArray();
            Assert.Equal(2, choices.Count(item => item.IsSelected));
            choices.First(item => item.IsSelected).IsSelected = false;
            Click(edit, "SaveTeamButton");
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Equal(1, Assert.Single(store.GetRogaineTeams(race)).MemberCount);
        }
        finally
        {
            window.Close();
        }

        static void Click(Window window, string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static long[] AddRoster(EventStore store, long race, string group, int count)
    {
        store.AddParticipants(race, Enumerable.Range(1, count).Select(number => new ParticipantRow
        {
            FamilyName = $"Учасник {number:00}", GivenName = "Тест", ClassName = group, Chip = (1000 + number).ToString()
        }).ToArray());
        return store.GetParticipants(race).Select(item => item.Id).ToArray();
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
