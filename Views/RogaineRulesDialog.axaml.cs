using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class RogaineRulesDialog : Window
{
    private readonly EventStore _store;
    private readonly long _eventId;
    private readonly ScoringRuleType _type;

    internal RogaineRulesDialog(EventStore store, long eventId, RogaineRules rules, bool isTeamRogaine = false)
    {
        _store = store;
        _eventId = eventId;
        _type = isTeamRogaine ? ScoringRuleType.Team : ScoringRuleType.Individual;
        InitializeComponent();
        TeamIntervalPanel.IsVisible = isTeamRogaine;
        if (isTeamRogaine)
            Title = "Правила командного рогейну";
        ShowRules(rules);
    }

    private void ShowRules(RogaineRules rules)
    {
        Limit.Text = CourseTimeLimit.FormatHours(rules.LimitMinutes);
        Penalty.Text = rules.PenaltyPerMinute.ToString(CultureInfo.InvariantCulture);
        MaxOvertime.Text = rules.MaxOvertimeMinutes?.ToString(CultureInfo.InvariantCulture);
        TeamControlInterval.Text = rules.MaxTeamControlIntervalMinutes?.ToString(CultureInfo.InvariantCulture);
        Error.IsVisible = false;
    }

    private RogaineRules ReadRules()
    {
        if (!CourseTimeLimit.TryParseHours(Limit.Text, out var limit))
        {
            Limit.Focus();
            throw new RegistrationException(CourseTimeLimit.InputError);
        }
        return new RogaineRules(limit,
            ReadNumber(Penalty, 0, RogaineRules.MaxPoints, "Штраф"),
            string.IsNullOrWhiteSpace(MaxOvertime.Text) ? null
                : ReadNumber(MaxOvertime, 0, RogaineRules.MaxLimitMinutes, "Максимальне перевищення ліміту"),
            TeamIntervalPanel.IsVisible && !string.IsNullOrWhiteSpace(TeamControlInterval.Text)
                ? ReadNumber(TeamControlInterval, 0, int.MaxValue, "Максимальний інтервал на КП") : null);
    }

    private async void Library(object? sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new ScoringLibraryDialog(_store, _eventId, new AppliedScoringRules(null, null), (_type, ReadRules()));
            if (await dialog.ShowDialog<ScoringRule?>(this) is { Rogaine: { } rules })
                ShowRules(rules);
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            DisplayError(error.Message);
        }
    }

    private async void Preview(object? sender, RoutedEventArgs e)
    {
        try
        {
            var rule = ScoringToml.Parse(ScoringToml.CreateRogaine("Поточні налаштування", _type, ReadRules()));
            await new ScoringPreviewDialog(_store, _eventId, rule).ShowDialog(this);
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            DisplayError(error.Message);
        }
    }

    private void Save(object? sender, RoutedEventArgs e)
    {
        try
        {
            var rules = ReadRules();
            _store.SetRogaineRules(_eventId, rules);
            Close(rules);
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            DisplayError(error.Message);
        }
    }

    private void DisplayError(string message)
    {
        Error.Text = message;
        Error.IsVisible = true;
    }

    private static int ReadNumber(TextBox input, int minimum, int maximum, string label)
    {
        if (int.TryParse(input.Text, out var number) && number >= minimum && number <= maximum)
            return number;
        input.Focus();
        throw new RegistrationException($"{label} має бути цілим числом від {minimum} до {maximum}.");
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close();
}
