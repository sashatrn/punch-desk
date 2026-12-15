using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class CompetitionDialog : Window
{
    private readonly EventStore _store;
    private readonly bool _isTest;

    public CompetitionDialog(EventStore store, bool isTest = false)
    {
        _store = store;
        _isTest = isTest;
        InitializeComponent();
        if (isTest)
        {
            Heading.Text = Title = "Нове тестове змагання";
            NameInput.Text = "Тренувальний старт";
        }

        DateInput.SelectedDate = DateTime.Today;
        DateInput.SelectedDateChanged += (_, _) => UpdateDateHint(hasError: false);
        DateInput.DateValidationError += (_, _) =>
        {
            // Clear the previous selection so it cannot be saved after an invalid edit.
            DateInput.SelectedDate = null;
            UpdateDateHint(hasError: true);
        };
        Opened += (_, _) =>
        {
            NameInput.Focus();
            if (_isTest)
                NameInput.SelectAll();
        };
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
            var name = NameInput.Text ?? "";
            var raceDate = DateOnly.FromDateTime(date);
            Close(_isTest ? _store.AddTestCompetition(name, raceDate) : _store.AddCompetition(name, raceDate));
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
