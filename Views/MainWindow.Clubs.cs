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
        ClubsGrid.ItemsSource = clubs;
        ClubsGrid.SelectedIndex = Array.FindIndex(clubs, club => club.Id == selectedId);
    }

    private void ClubSelectionChanged(object? sender, SelectionChangedEventArgs e) =>
        EditClubButton.IsEnabled = ClubsGrid.SelectedItem is Club;

    private async void AddClub(object? sender, RoutedEventArgs e) => await EditClubAsync(null);

    private async void EditClub(object? sender, RoutedEventArgs e)
    {
        if (ClubsGrid.SelectedItem is Club club)
            await EditClubAsync(club);
    }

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
