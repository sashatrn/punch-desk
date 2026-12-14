using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class ParticipantDialog : Window
{
    private readonly EventStore _store;
    private readonly long _eventId;

    public ParticipantDialog(EventStore store, long eventId, IReadOnlyList<RaceClass> classes)
    {
        _store = store;
        _eventId = eventId;
        InitializeComponent();
        ClassInput.ItemsSource = classes;
        if (classes.Count == 1)
            ClassInput.SelectedIndex = 0;
        Opened += (_, _) => FamilyInput.Focus();
    }

    private void Save(object? sender, RoutedEventArgs e)
    {
        try
        {
            _store.AddParticipants(_eventId, [new ParticipantRow
            {
                FamilyName = FamilyInput.Text ?? "", GivenName = GivenInput.Text ?? "",
                ClassName = (ClassInput.SelectedItem as RaceClass)?.Name ?? "",
                Club = ClubInput.Text ?? "", Chip = ChipInput.Text ?? "",
            }]);
            Close(true);
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            Error.Text = error.Message;
            Error.IsVisible = true;
        }
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close(false);
}
