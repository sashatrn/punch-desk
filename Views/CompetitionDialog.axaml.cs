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
        DateInput.SelectedDate = DateTime.Today;
        DateInput.SelectedDateChanged += (_, _) => UpdateDateHint(hasError: false);
        DateInput.DateValidationError += (_, _) =>
        {
            // Clear the previous selection so it cannot be saved after an invalid edit.
            DateInput.SelectedDate = null;
            UpdateDateHint(hasError: true);
        };
        Opened += (_, _) => NameInput.Focus();
    }

    private void Save(object? sender, RoutedEventArgs e)
    {
        if (DateInput.SelectedDate is not { } date)
        {
            UpdateDateHint(hasError: true);
            return;
        }

        UpdateDateHint(hasError: false);
        try
        {
            Close(_store.AddCompetition(NameInput.Text ?? "", DateOnly.FromDateTime(date)));
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            Error.Text = error.Message;
            Error.IsVisible = true;
        }
    }

    private void UpdateDateHint(bool hasError)
    {
        DateHint.Text = hasError ? "Некоректна дата (ДД.ММ.РРРР)." : "Формат ДД.ММ.РРРР";
        DateHint.Classes.Set("error", hasError);
        DateHint.Classes.Set("muted", !hasError);
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close();
}
