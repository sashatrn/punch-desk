using Avalonia.Controls;
using Avalonia.Interactivity;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class MainWindow
{
    private void ShowControlPoints(object? sender, RoutedEventArgs args)
    {
        if (_event is { } competition && Run(() => RefreshControlPoints(competition.Id)))
            ShowSection(Section.ControlPoints);
    }

    private void RefreshControlPoints(long eventId)
    {
        var points = _store.GetControlPoints(eventId);
        ControlPointsGrid.Columns.First(column => Equals(column.ColumnKey, "points")).IsVisible = _event?.Rogaine is not null;
        ControlPointsGrid.ItemsSource = points;
        ControlPointsEmpty.IsVisible = points.Count == 0;
    }

    private void ControlPointSelectionChanged(object? sender, SelectionChangedEventArgs args) =>
        EditControlPointButton.IsEnabled = DeleteControlPointButton.IsEnabled = ControlPointsGrid.SelectedItem is ControlPoint;

    private void SortControlPoints(object? sender, DataGridColumnEventArgs e)
    {
        switch (e.Column.ColumnKey)
        {
            case "code":
                SortNullableColumn(ControlPointsGrid, e, (ControlPoint point) => point.Code);
                break;
            case "points":
                SortNullableColumn(ControlPointsGrid, e, (ControlPoint point) => point.Points);
                break;
            case "geo-position":
                SortNullableColumn<ControlPoint, (double, double)>(ControlPointsGrid, e,
                    point => point.Position is { } position ? (position.Latitude, position.Longitude) : null);
                break;
            case "map-position":
                SortNullableColumn<ControlPoint, (double, double)>(ControlPointsGrid, e,
                    point => point.MapPosition is { } position ? (position.X, position.Y) : null);
                break;
        }
    }

    private async void AddControlPoint(object? sender, RoutedEventArgs args) => await ShowControlPointDialog(null);

    private async void EditControlPoint(object? sender, RoutedEventArgs args)
    {
        if (ControlPointsGrid.SelectedItem is ControlPoint point)
            await ShowControlPointDialog(point);
    }

    private Task ShowControlPointDialog(ControlPoint? point) => ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition)
            return;
        var dialog = new ControlPointDialog(_store, competition.Id, point, isRogaine: competition.Rogaine is not null);
        if (await dialog.ShowDialog<bool>(this) && _event?.Id == competition.Id)
        {
            RefreshControlPoints(competition.Id);
            RefreshSetup(competition.Id);
        }
    });
}
