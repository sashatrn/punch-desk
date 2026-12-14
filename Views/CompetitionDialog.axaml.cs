using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class CompetitionDialog : Window
{
    private readonly EventStore _store;

    public CompetitionDialog(EventStore store)
    {
        _store = store;
        InitializeComponent();
        DateInput.SelectedDate = DateTimeOffset.Now;
        Opened += (_, _) => NameInput.Focus();
    }

    private void Save(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (DateInput.SelectedDate is not { } date)
                throw new RegistrationException("Виберіть дату змагання.");

            Close(_store.AddCompetition(NameInput.Text ?? "", DateOnly.FromDateTime(date.DateTime)));
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            Error.Text = error.Message;
            Error.IsVisible = true;
        }
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close();
}
