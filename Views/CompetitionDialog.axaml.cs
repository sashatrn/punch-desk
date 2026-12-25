using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class CompetitionDialog : Window
{
    private readonly EventStore _store;
    private readonly bool _isTest;
    private readonly long? _competitionId;

    public CompetitionDialog(EventStore store, bool isTest = false, long? competitionId = null)
    {
        _store = store;
        _isTest = isTest;
        _competitionId = competitionId;
        InitializeComponent();
        if (isTest)
        {
            Heading.Text = Title = "Нове тестове змагання";
            NameInput.Text = "Тренувальний старт";
        }

        DateInput.SelectedDate = DateTime.Today;
        if (competitionId is long race)
        {
            FormatPanel.IsVisible = false;
            var last = store.GetStages(race).Last();
            Heading.Text = Title = "Новий етап";
            NameInput.PlaceholderText = "Назва етапу";
            AutomationProperties.SetName(NameInput, "Назва етапу");
            NameInput.Text = $"Етап {last.Number + 1}";
            DateInput.SelectedDate = (last.Date < DateOnly.MaxValue ? last.Date.AddDays(1) : last.Date).ToDateTime(TimeOnly.MinValue);
        }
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
            if (_isTest || _competitionId.HasValue)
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
            var format = CompetitionFormat.SelectedIndex switch
            {
                1 => Data.CompetitionFormat.Rogaine,
                2 => Data.CompetitionFormat.TeamRogaine,
                3 => Data.CompetitionFormat.Relay,
                _ => Data.CompetitionFormat.Classic
            };
            Close(_competitionId is long race ? _store.AddStage(race, name, raceDate).Id
                : _store.AddCompetition(name, raceDate, format, _isTest));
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
