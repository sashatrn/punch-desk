using Avalonia.Controls;
using Avalonia.Interactivity;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class MainWindow
{
    private void ShowRogaineTeams(object? sender, RoutedEventArgs e)
    {
        if (_event is { IsRelay: true } relay)
        {
            if (Run(() => RefreshRelayTeams(relay.Id)))
                ShowSection(Section.Teams);
            return;
        }
        if (_event is not { IsTeamRogaine: true } competition)
            return;

        if (Run(() =>
        {
            ShowStoredTeamStart(_store.GetTeamRogaineStart(competition.Id));
            RefreshRogaineTeams(competition.Id);
        }))
            ShowSection(Section.Teams);
    }

    private void ShowStoredTeamStart(TimeOnly? start)
    {
        var value = start is { } time ? StartDraw.FormatTime(time) : null;
        TeamRogaineStart.Text = value;
        TeamRogaineStartStatus.Text = value is null ? "Старт ще не задано" : $"Збережено · {value}";
    }

    private void SaveTeamRogaineStart(object? sender, RoutedEventArgs e)
    {
        if (_event is not { IsTeamRogaine: true } competition)
            return;

        Run(() =>
        {
            TimeOnly? start = null;
            if (!string.IsNullOrWhiteSpace(TeamRogaineStart.Text))
            {
                if (!StartDraw.TryParseTime(TeamRogaineStart.Text, out var time))
                {
                    TeamRogaineStart.Focus();
                    throw new RegistrationException("Введіть час спільного старту у форматі ГГ:ХХ або ГГ:ХХ:СС.");
                }
                start = time;
            }
            _store.SetTeamRogaineStart(competition.Id, start);
            ShowStoredTeamStart(start);
        });
    }

    private void RefreshRogaineTeams(long eventId, long? selectedId = null)
    {
        selectedId ??= (RogaineTeamsGrid.SelectedItem as RogaineTeam)?.Id;
        var teams = _store.GetRogaineTeams(eventId).ToArray();
        RogaineTeamsGrid.ItemsSource = teams;
        RogaineTeamsGrid.SelectedItem = teams.FirstOrDefault(team => team.Id == selectedId);
        RogaineTeamsEmpty.Text = !_classes.Any(group => group.CourseId > 0) ? "Спочатку додайте групу з дистанцією."
            : _participants.Count == 0 ? "Спочатку зареєструйте учасників."
            : "Додайте першу команду.";
        RogaineTeamsEmpty.IsVisible = teams.Length == 0;
        var assigned = teams.SelectMany(team => team.Members).Select(member => member.ParticipantId).ToHashSet();
        AddRogaineTeamButton.IsEnabled = _classes.Any(group => group.CourseId > 0) && _participants.Any(row => !assigned.Contains(row.Id));
        UpdateRogaineTeamActions();
    }

    private void RogaineTeamSelectionChanged(object? sender, SelectionChangedEventArgs e) => UpdateRogaineTeamActions();

    private void UpdateRogaineTeamActions() =>
        EditRogaineTeamButton.IsEnabled = DeleteRogaineTeamButton.IsEnabled = RogaineTeamsGrid.SelectedItem is RogaineTeam;

    private async void AddRogaineTeam(object? sender, RoutedEventArgs e) => await EditRogaineTeamAsync(null);

    private async void EditRogaineTeam(object? sender, RoutedEventArgs e)
    {
        if (RogaineTeamsGrid.SelectedItem is RogaineTeam team)
            await EditRogaineTeamAsync(team);
    }

    private Task EditRogaineTeamAsync(RogaineTeam? team) => ShowRegistrationDialog(async () =>
    {
        if (_event is not { IsTeamRogaine: true } competition)
            return;

        var dialog = new RogaineTeamDialog(_store, competition.Id, team);
        if (await dialog.ShowDialog<long?>(this) is long id && _event?.Id == competition.Id)
        {
            RefreshParticipants(competition.Id);
            RefreshRogaineTeams(competition.Id, id);
        }
    });

    private async void DeleteRogaineTeam(object? sender, RoutedEventArgs e) => await ShowRegistrationDialog(async () =>
    {
        if (_event is not { IsTeamRogaine: true } competition || RogaineTeamsGrid.SelectedItem is not RogaineTeam team)
            return;

        var dialog = new ReadoutConfirmationDialog("Видалити команду", $"Видалити команду «{team.Name}»? Її учасників можна буде додати до інших команд.", "Видалити");
        if (!await dialog.ShowDialog<bool>(this) || _event?.Id != competition.Id)
            return;

        _store.DeleteRogaineTeam(competition.Id, team.Id);
        RefreshParticipants(competition.Id);
        RefreshRogaineTeams(competition.Id);
    });
}
