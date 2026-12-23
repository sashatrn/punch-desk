using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using PunchDesk.Data;
using PunchDesk.LiveResults;
using PunchDesk.Reports;

namespace PunchDesk.Views;

public partial class MainWindow
{
    private LiveResultsServer? _resultsServer;
    private bool _resultsWindowClosed;
    private (NativeMenuItem Open, NativeMenuItem Export, NativeMenuItem Scoring)? _nativeResultsMenu;

    private NativeMenuItem CreateNativeResultsMenu()
    {
        var open = new NativeMenuItem("Відкрити живі результати");
        var export = new NativeMenuItem("Експортувати PDF…");
        var scoring = new NativeMenuItem("Нарахування балів…");
        open.Click += async (_, _) => await OpenLiveResults();
        export.Click += async (_, _) => await SaveResultsPdf();
        scoring.Click += async (_, _) => await EditResultScoring();
        _nativeResultsMenu = (open, export, scoring);
        return new NativeMenuItem("Результати")
        {
            Menu = new NativeMenu { open, export, scoring }
        };
    }

    private void UpdateResultsMenu(bool enabled)
    {
        OpenLiveResultsMenu.IsEnabled = ExportResultsPdfMenu.IsEnabled = ResultScoringMenu.IsEnabled = enabled;
        if (_nativeResultsMenu is { } native)
            native.Open.IsEnabled = native.Export.IsEnabled = native.Scoring.IsEnabled = enabled;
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
                var server = await LiveResultsServer.StartAsync(_rootStore);
                if (_resultsWindowClosed)
                {
                    await server.DisposeAsync();
                    return;
                }
                _resultsServer = server;
            }

            var address = _resultsServer.GetAddress(competition.Id, _stages.Count > 1 ? _stage?.Id : null);
            if (_event?.Id == competition.Id && !await Launcher.LaunchUriAsync(address))
                ShowError($"Не вдалося відкрити браузер. Адреса табло {address}");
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

    private async void ExportResultsPdf(object? sender, RoutedEventArgs e) => await SaveResultsPdf();

    private Task SaveResultsPdf() => ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition)
            return;

        var store = _store;
        try
        {
            using var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Зберегти результати в PDF",
                SuggestedFileName = $"Результати {StageDateFileLabel(competition)}.pdf",
                DefaultExtension = "pdf",
                FileTypeChoices =
                [
                    new FilePickerFileType("PDF")
                    {
                        Patterns = ["*.pdf"], MimeTypes = ["application/pdf"],
                        AppleUniformTypeIdentifiers = ["com.adobe.pdf"]
                    }
                ],
                ShowOverwritePrompt = true
            });
            if (file is null || _event?.Id != competition.Id)
                return;

            var pdf = await Task.Run(() =>
            {
                var snapshot = store.GetResults(competition.Id)
                    ?? throw new RegistrationException("Змагання вже немає в базі.");
                return ResultsPdf.Create(IndividualResultsReport.From(snapshot));
            });

            await using var output = await file.OpenWriteAsync();
            if (output.CanSeek)
                output.SetLength(0);
            await output.WriteAsync(pdf);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowError($"Не вдалося зберегти PDF. {error.Message}");
        }
    });

    private async void ChangeResultScoring(object? sender, RoutedEventArgs e) => await EditResultScoring();

    private Task EditResultScoring() => ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition)
            return;

        var choice = await new ResultScoringDialog(competition.Scoring, competition.TeamScoring).ShowDialog<ResultScoringSelection?>(this);
        if (choice is { } scoring && _event?.Id == competition.Id)
        {
            _store.SetResultScoring(competition.Id, scoring.Individual, scoring.Team);
            _event = competition with { Scoring = scoring.Individual, TeamScoring = scoring.Team };
            if (competition.TeamScoring != scoring.Team)
                RefreshClassList();
        }
    });
}
