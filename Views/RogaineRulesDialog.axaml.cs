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

    internal RogaineRulesDialog(EventStore store, long eventId, RogaineRules rules, bool isTeamRogaine = false)
    {
        _store = store;
        _eventId = eventId;
        InitializeComponent();
        Limit.Text = CourseTimeLimit.FormatHours(rules.LimitMinutes);
        Penalty.Text = rules.PenaltyPerMinute.ToString(CultureInfo.InvariantCulture);
        MaxOvertime.Text = rules.MaxOvertimeMinutes?.ToString(CultureInfo.InvariantCulture);
        TeamIntervalPanel.IsVisible = isTeamRogaine;
        if (isTeamRogaine)
        {
            Title = "Правила командного рогейну";
            TeamControlInterval.Text = rules.MaxTeamControlIntervalMinutes?.ToString(CultureInfo.InvariantCulture);
        }
    }

    private void Save(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (!CourseTimeLimit.TryParseHours(Limit.Text, out var limit))
            {
                Limit.Focus();
                throw new RegistrationException(CourseTimeLimit.InputError);
            }

            var rules = new RogaineRules(limit,
                ReadNumber(Penalty, 0, RogaineRules.MaxPoints, "Штраф"),
                string.IsNullOrWhiteSpace(MaxOvertime.Text) ? null
                    : ReadNumber(MaxOvertime, 0, RogaineRules.MaxLimitMinutes, "Максимальне перевищення ліміту"),
                TeamIntervalPanel.IsVisible && !string.IsNullOrWhiteSpace(TeamControlInterval.Text)
                    ? ReadNumber(TeamControlInterval, 0, int.MaxValue, "Максимальний інтервал на КП") : null);
            _store.SetRogaineRules(_eventId, rules);
            Close(rules);
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            Error.Text = error.Message;
            Error.IsVisible = true;
        }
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
