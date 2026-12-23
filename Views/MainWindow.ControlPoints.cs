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
        ControlPointsGrid.ItemsSource = points;
        ControlPointsEmpty.IsVisible = points.Count == 0;
    }

    private void ControlPointSelectionChanged(object? sender, SelectionChangedEventArgs args) =>
        EditControlPointButton.IsEnabled = DeleteControlPointButton.IsEnabled = ControlPointsGrid.SelectedItem is ControlPoint;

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
        var dialog = new ControlPointDialog(_store, competition.Id, point);
        if (await dialog.ShowDialog<bool>(this) && _event?.Id == competition.Id)
        {
            RefreshControlPoints(competition.Id);
            RefreshSetup(competition.Id);
        }
    });
}
