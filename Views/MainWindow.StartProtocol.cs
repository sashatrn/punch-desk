using Avalonia.Interactivity;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class MainWindow
{
    private void ShowStartProtocol(object? sender, RoutedEventArgs args)
    {
        if (_event is { } competition && Run(() => RefreshStartProtocol(competition.Id)))
            ShowSection(Section.StartProtocol);
    }

    private void RefreshStartProtocol(long eventId)
    {
        var protocol = _store.GetStartProtocol(eventId);
        var assigned = protocol.Entries.Where(entry => entry.Time.HasValue).OrderBy(entry => entry.Time).ToArray();
        StartProtocolGrid.ItemsSource = assigned;
        StartProtocolSummary.Text = assigned.Length == 0 ? "Стартові часи ще не збережено."
            : $"Старт призначено: {assigned.Length} з {protocol.Entries.Count}";
        AutomaticStartDrawButton.IsEnabled = ManualStartDrawButton.IsEnabled = protocol.Entries.Count > 0;
    }

    private async void DrawStartsAutomatically(object? sender, RoutedEventArgs args) => await OpenStartDraw(automatic: true);

    private async void DrawStartsManually(object? sender, RoutedEventArgs args) => await OpenStartDraw(automatic: false);

    private Task OpenStartDraw(bool automatic) => ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition)
            return;

        var dialog = new StartDrawDialog(_store, competition, automatic);
        if (await dialog.ShowDialog<bool>(this) && _event?.Id == competition.Id)
            RefreshStartProtocol(competition.Id);
    });
}
