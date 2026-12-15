using Avalonia.Controls;
using Avalonia.Interactivity;
using PunchDesk.Data;
using PunchDesk.LiveResults;

namespace PunchDesk.Views;

public partial class MainWindow
{
    private LiveResultsServer? _resultsServer;
    private bool _resultsWindowClosed;
    private (NativeMenuItem Open, NativeMenuItem Scoring)? _nativeResultsMenu;

    private NativeMenuItem CreateNativeResultsMenu()
    {
        var open = new NativeMenuItem("Відкрити живі результати");
        var scoring = new NativeMenuItem("Нарахування балів…");
        open.Click += async (_, _) => await OpenLiveResults();
        scoring.Click += async (_, _) => await EditResultScoring();
        _nativeResultsMenu = (open, scoring);
        return new NativeMenuItem("Результати")
        {
            Menu = new NativeMenu { open, scoring }
        };
    }

    private void UpdateResultsMenu(bool enabled)
    {
        OpenLiveResultsMenu.IsEnabled = ResultScoringMenu.IsEnabled = enabled;
        if (_nativeResultsMenu is { } native)
            native.Open.IsEnabled = native.Scoring.IsEnabled = enabled;
    }

    private async void ShowLiveResults(object? sender, RoutedEventArgs e) => await OpenLiveResults();

    private Task OpenLiveResults() => ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition)
            return;

        try
        {
            if (_resultsServer is null)
            {
                var server = await LiveResultsServer.StartAsync(_store);
                if (_resultsWindowClosed)
                {
                    await server.DisposeAsync();
                    return;
                }
                _resultsServer = server;
            }

            if (_event?.Id == competition.Id && !await Launcher.LaunchUriAsync(_resultsServer.GetAddress(competition.Id)))
                ShowError($"Не вдалося відкрити браузер. Адреса табло {_resultsServer.GetAddress(competition.Id)}");
        }
        catch (Exception error) when (error is IOException or InvalidOperationException
            or System.Net.Sockets.SocketException or System.ComponentModel.Win32Exception)
        {
            ShowError($"Не вдалося відкрити живі результати. {error.Message}");
        }
    });

    private async Task CloseLiveResults()
    {
        _resultsWindowClosed = true;
        if (_resultsServer is { } server)
            await server.DisposeAsync();
    }

    private async void ChangeResultScoring(object? sender, RoutedEventArgs e) => await EditResultScoring();

    private Task EditResultScoring() => ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition)
            return;

        var choice = await new ResultScoringDialog(competition.Scoring).ShowDialog<ResultScoring?>(this);
        if (choice is { } scoring && _event?.Id == competition.Id)
        {
            _store.SetResultScoring(competition.Id, scoring);
            _event = competition with { Scoring = scoring };
        }
    });
}
