using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class RogaineRulesDialog : Window
{
    private readonly EventStore _store;
    private readonly long _eventId;
    private readonly Dictionary<int, TextBox> _inputs = [];

    internal RogaineRulesDialog(EventStore store, long eventId, RogaineRules rules)
    {
        _store = store;
        _eventId = eventId;
        InitializeComponent();
        Limit.Text = rules.LimitMinutes.ToString(CultureInfo.InvariantCulture);
        Penalty.Text = rules.PenaltyPerMinute.ToString(CultureInfo.InvariantCulture);
        MaxOvertime.Text = rules.MaxOvertimeMinutes?.ToString(CultureInfo.InvariantCulture);

        foreach (var (code, points) in store.GetRogainePoints(eventId))
        {
            var input = new TextBox { Text = points.ToString(CultureInfo.InvariantCulture), Classes = { "form-control" } };
            AutomationProperties.SetName(input, $"Бали за КП {code}");
            var label = new TextBlock { Text = $"КП {code}", VerticalAlignment = VerticalAlignment.Center };
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,120"), Children = { label, input } };
            Grid.SetColumn(input, 1);
            PointInputs.Children.Add(row);
            _inputs.Add(code, input);
        }
        EmptyControls.IsVisible = _inputs.Count == 0;
    }

    private void Save(object? sender, RoutedEventArgs e)
    {
        try
        {
            var rules = new RogaineRules(
                ReadNumber(Limit, 1, RogaineRules.MaxLimitMinutes, "Ліміт часу"),
                ReadNumber(Penalty, 0, RogaineRules.MaxPoints, "Штраф"),
                string.IsNullOrWhiteSpace(MaxOvertime.Text) ? null
                    : ReadNumber(MaxOvertime, 0, RogaineRules.MaxLimitMinutes, "Максимальне перевищення ліміту"));
            var points = _inputs.ToDictionary(item => item.Key,
                item => ReadNumber(item.Value, 0, RogaineRules.MaxPoints, $"Бали за КП {item.Key}"));
            _store.SetRogaineSettings(_eventId, new RogaineSettings(rules, points));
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
