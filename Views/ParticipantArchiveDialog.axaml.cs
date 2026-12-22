using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class ParticipantArchiveDialog : Window
{
    private readonly EventStore _store;
    private readonly long _eventId;
    internal long? LastRestoredId { get; private set; }

    internal ParticipantArchiveDialog(EventStore store, long eventId)
    {
        _store = store;
        _eventId = eventId;
        InitializeComponent();
        Refresh();
    }

    private void Refresh()
    {
        var participants = _store.GetArchivedParticipants(_eventId);
        Participants.ItemsSource = participants;
        Participants.SelectedIndex = participants.Count > 0 ? 0 : -1;
        EmptyArchive.IsVisible = participants.Count == 0;
        ShowSelection();
    }

    private void SelectParticipant(object? sender, SelectionChangedEventArgs e) => ShowSelection();

    private void ShowSelection()
    {
        var participant = Participants.SelectedItem as ParticipantRow;
        Chip.IsEnabled = RestoreButton.IsEnabled = participant is not null;
        Chip.Text = participant?.Chip;
        Feedback.Text = null;
    }

    private void Restore(object? sender, RoutedEventArgs e)
    {
        if (Participants.SelectedItem is not ParticipantRow participant)
            return;

        try
        {
            _store.RestoreParticipant(_eventId, participant.Id, Chip.Text);
            LastRestoredId = participant.Id;
            Refresh();
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            Feedback.Text = error.Message;
        }
    }

    private void CloseArchive(object? sender, RoutedEventArgs e) => Close();
}
