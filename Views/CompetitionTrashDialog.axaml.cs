using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class CompetitionTrashDialog : Window
{
    private readonly EventStore _store;

    internal CompetitionTrashDialog(EventStore store)
    {
        _store = store;
        InitializeComponent();
        Refresh();
    }

    private void Refresh()
    {
        var competitions = _store.GetTrashedCompetitions();
        Competitions.ItemsSource = competitions;
        Competitions.SelectedIndex = competitions.Count > 0 ? 0 : -1;
        EmptyTrash.IsVisible = competitions.Count == 0;
        UpdateSelection();
    }

    private void SelectionChanged(object? sender, SelectionChangedEventArgs e) => UpdateSelection();

    private void UpdateSelection()
    {
        RestoreButton.IsEnabled = DeleteButton.IsEnabled = Competitions.SelectedItem is Competition;
        Feedback.Text = null;
    }

    private void Restore(object? sender, RoutedEventArgs e)
    {
        if (Competitions.SelectedItem is Competition competition)
            Apply(() => _store.SetCompetitionTrashed(competition.Id, trashed: false));
    }

    private async void DeletePermanently(object? sender, RoutedEventArgs e)
    {
        if (Competitions.SelectedItem is not Competition competition)
            return;

        var confirmation = new ReadoutConfirmationDialog("Остаточно видалити змагання",
            $"Остаточно видалити «{competition.DisplayName}» від {competition.DisplayDate}?\n\nУсі учасники, старти, групи, дистанції, КП і зчитки цього змагання буде видалено без можливості відновлення.",
            "Видалити остаточно");
        if (await confirmation.ShowDialog<bool>(this))
            Apply(() => _store.PermanentlyDeleteCompetition(competition.Id));
    }

    private void Apply(Action change)
    {
        try
        {
            change();
            Refresh();
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            Feedback.Text = error.Message;
        }
    }

    private void CloseTrash(object? sender, RoutedEventArgs e) => Close();
}
