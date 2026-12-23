using Avalonia.Controls;
using Avalonia.Interactivity;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class MainWindow
{
    private void ShowClubs(object? sender, RoutedEventArgs e)
    {
        if (_event is { } competition && Run(() => RefreshClubs(competition.Id)))
            ShowSection(Section.Clubs);
    }

    private void RefreshClubs(long eventId, long? selectedId = null)
    {
        selectedId ??= (ClubsGrid.SelectedItem as Club)?.Id;
        var clubs = _store.GetClubs(eventId).ToArray();
        ClubsGrid.SelectedIndex = -1;
        ClubsGrid.ItemsSource = clubs;
        ClubsEmpty.IsVisible = clubs.Length == 0;
        ClubsGrid.SelectedIndex = Array.FindIndex(clubs, club => club.Id == selectedId);
        UpdateClubActions();
    }

    private void ClubSelectionChanged(object? sender, SelectionChangedEventArgs e) => UpdateClubActions();

    private void UpdateClubActions() =>
        EditClubButton.IsEnabled = DeleteClubButton.IsEnabled = ClubsGrid.SelectedIndex >= 0;

    private async void AddClub(object? sender, RoutedEventArgs e) => await EditClubAsync(null);

    private async void EditClub(object? sender, RoutedEventArgs e)
    {
        if (ClubsGrid.SelectedItem is Club club)
            await EditClubAsync(club);
    }

    private async void DeleteClub(object? sender, RoutedEventArgs e) => await ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition || ClubsGrid.SelectedItem is not Club club)
            return;

        var preview = _store.GetClubRemoval(competition.Id, club.Id);
        var prompt = $"Видалити клуб «{preview.Club.Name}»?";
        Club? destination = null;
        if (preview.HasParticipants)
        {
            var counts = $"Учасників у списку — {preview.Club.ParticipantCount}.";
            if (preview.ArchivedParticipants > 0)
                counts += $" В архіві — {preview.ArchivedParticipants}.";

            var candidates = _store.GetClubs(competition.Id).Where(item => item.Id != club.Id).ToArray();
            string[] choices = ["Залишити без клубу", ..candidates.Select(item => $"Перенести до «{item.Name}»")];
            var confirmation = new ReadoutConfirmationDialog("Видалити клуб", $"{prompt}\n\n{counts}",
                "Видалити", "Виберіть дію для учасників", choices);
            if (!await confirmation.ShowDialog<bool>(this) || confirmation.DestinationIndex < 0 || _event?.Id != competition.Id)
                return;
            if (confirmation.DestinationIndex > 0)
                destination = candidates[confirmation.DestinationIndex - 1];
        }
        else if (!await new ReadoutConfirmationDialog("Видалити клуб", prompt, "Видалити").ShowDialog<bool>(this)
                 || _event?.Id != competition.Id)
        {
            return;
        }

        _store.DeleteClub(competition.Id, preview, destination);
        RefreshClubs(competition.Id, destination?.Id);
        RefreshParticipants(competition.Id);
    });

    private Task EditClubAsync(Club? club) => ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition)
            return;

        var dialog = new ClubDialog(_store, competition.Id, club);
        if (await dialog.ShowDialog<long?>(this) is long id && _event?.Id == competition.Id)
        {
            RefreshClubs(competition.Id, id);
            if (club is not null)
                RefreshParticipants(competition.Id);
        }
    });
}
