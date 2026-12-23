using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class ControlPointDialog : Window
{
    private readonly EventStore _store;
    private readonly long _eventId;
    private readonly ControlPoint _point;

    internal ControlPointDialog(EventStore store, long eventId, ControlPoint? point, bool isRogaine = false)
    {
        _store = store;
        _eventId = eventId;
        _point = point ?? new ControlPoint("", null);
        InitializeComponent();
        Title = point is null ? "Новий КП" : "Редагування КП";
        NameInput.Text = _point.Name;
        CodeInput.Text = _point.Code is { } code ? CourseControl.FormatCode(code) : "";
        LatitudeInput.Text = Format(_point.Position?.Latitude);
        LongitudeInput.Text = Format(_point.Position?.Longitude);
        XInput.Text = Format(_point.MapPosition?.X);
        YInput.Text = Format(_point.MapPosition?.Y);
        UnitInput.SelectedIndex = _point.MapPosition?.Unit == "px" ? 1 : 0;
        PointsPanel.IsVisible = isRogaine && _point.Kind == "Control";
        if (PointsPanel.IsVisible)
        {
            var scores = store.GetRogainePoints(eventId);
            var selectedCode = _point.Code;
            ShowPoints(selectedCode);
            CodeInput.PropertyChanged += (_, change) =>
            {
                if (change.Property != TextBox.TextProperty)
                    return;
                var newCode = CourseControl.ParseCode(CodeInput.Text);
                if (newCode == selectedCode)
                    return;
                selectedCode = newCode;
                ShowPoints(newCode);
            };

            void ShowPoints(int? stationCode)
            {
                var points = stationCode is int station ? scores.GetValueOrDefault(station, RogaineRules.DefaultControlPoints)
                    : RogaineRules.DefaultControlPoints;
                PointsInput.Text = points.ToString(CultureInfo.InvariantCulture);
            }
        }
    }

    private void Save(object? sender, RoutedEventArgs args)
    {
        try
        {
            var code = CourseControl.ParseCode(CodeInput.Text);
            if (code is null && (_point.Kind == "Control" || !string.IsNullOrWhiteSpace(CodeInput.Text)))
                throw new RegistrationException("Введіть цілий додатний код станції.");
            var geo = ParsePair(LatitudeInput.Text, LongitudeInput.Text, "Введіть широту й довготу числами.");
            if (geo is { } position && (position.First is < -90 or > 90 || position.Second is < -180 or > 180))
                throw new RegistrationException("Широта має бути від −90 до 90, довгота — від −180 до 180.");
            var map = ParsePair(XInput.Text, YInput.Text, "Введіть координати X і Y числами.");
            int? points = PointsPanel.IsVisible ? ReadPoints() : null;
            _store.UpdateControlPoint(_eventId, _point with
            {
                Name = NameInput.Text ?? "",
                Code = code,
                Position = geo is { } g ? new GeoPosition(g.First, g.Second) : null,
                MapPosition = map is { } m ? new MapPosition(m.First, m.Second, UnitInput.SelectedIndex == 1 ? "px" : "mm") : null
            }, points);
            Close(true);
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            Error.Text = error.Message;
            Error.IsVisible = true;
        }
    }

    private int ReadPoints()
    {
        if (int.TryParse(PointsInput.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var points) && points >= 0)
            return points;
        PointsInput.Focus();
        throw new RegistrationException("Введіть ціле невід’ємне число балів.");
    }

    private static (double First, double Second)? ParsePair(string? first, string? second, string error)
    {
        if (string.IsNullOrWhiteSpace(first) && string.IsNullOrWhiteSpace(second))
            return null;
        if (TryNumber(first, out var a) && TryNumber(second, out var b))
            return (a, b);
        throw new RegistrationException(error);
    }

    private static bool TryNumber(string? text, out double value) =>
        double.TryParse(text?.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

    private static string? Format(double? value) => value?.ToString("R", CultureInfo.InvariantCulture);

    private void Cancel(object? sender, RoutedEventArgs args) => Close(false);
}
