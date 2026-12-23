using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class ClubDialog : Window
{
    private readonly EventStore _store;
    private readonly long _eventId;
    private readonly long? _clubId;

    internal ClubDialog(EventStore store, long eventId, Club? club)
    {
        _store = store;
        _eventId = eventId;
        _clubId = club?.Id;
        InitializeComponent();
        Title = club is null ? "Новий клуб" : "Редагувати клуб";
        NameInput.Text = club?.Name;
        Opened += (_, _) => NameInput.Focus();
    }

    private void Save(object? sender, RoutedEventArgs e)
    {
        try
        {
            Close(_store.SaveClub(_eventId, _clubId, NameInput.Text));
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            Error.Text = error.Message;
            Error.IsVisible = true;
        }
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close();
}
