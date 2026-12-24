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
    private NativeMenuItem? _nativePdfAppearance;
    private bool _resultsWindowClosed;
    private (NativeMenuItem Open, NativeMenuItem Export, NativeMenuItem Scoring, NativeMenuItem Overall, NativeMenuItem ExportOverall)? _nativeResultsMenu;

    private NativeMenuItem CreateNativeResultsMenu()
    {
        var open = new NativeMenuItem("Відкрити живі результати");
        var export = new NativeMenuItem("Експортувати PDF…");
        var scoring = new NativeMenuItem("Нарахування балів…");
        open.Click += async (_, _) => await OpenLiveResults();
        export.Click += async (_, _) => await SaveResultsPdf();
        scoring.Click += async (_, _) => await EditResultScoring();
        var overall = new NativeMenuItem("Налаштувати підсумок…");
        var exportOverall = new NativeMenuItem("Експортувати підсумок PDF…");
        overall.Click += async (_, _) => await EditOverallResults();
        exportOverall.Click += async (_, _) => await SaveResultsPdf(overall: true);
        _nativeResultsMenu = (open, export, scoring, overall, exportOverall);
        return new NativeMenuItem("Результати")
        {
            Menu = new NativeMenu { open, export, scoring, overall, exportOverall }
        };
    }

    private void UpdateResultsMenu(bool enabled)
    {
        OpenLiveResultsMenu.IsEnabled = ExportResultsPdfMenu.IsEnabled = enabled;
        ResultScoringMenu.IsEnabled = enabled;
        var scoringHeader = _event switch
        {
            { IsTeamRogaine: true } => "Правила командного рогейну…",
            { Rogaine: not null } => "Правила рогейну…",
            _ => "Нарахування балів…"
        };
        ResultScoringMenu.Header = scoringHeader;
        if (_nativeResultsMenu is { } native)
        {
            native.Open.IsEnabled = native.Export.IsEnabled = enabled;
            native.Scoring.IsEnabled = enabled;
            native.Scoring.Header = scoringHeader;
        }
        UpdateOverallResultsMenu(enabled);
    }

    private void UpdateOverallResultsMenu(bool enabled)
    {
        var show = enabled && _stages.Count > 1;
        OverallResultsMenu.IsVisible = ExportOverallPdfMenu.IsVisible = show;
        if (_nativeResultsMenu is { } native)
            native.Overall.IsVisible = native.ExportOverall.IsVisible = show;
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

    private async void ExportOverallPdf(object? sender, RoutedEventArgs e) => await SaveResultsPdf(overall: true);

    private async void ShowPdfAppearance(object? sender, RoutedEventArgs e) => await EditPdfAppearance();

    private Task EditPdfAppearance() => ShowRegistrationDialog(async () =>
    {
        if (_event is { } competition)
            await new PdfAppearanceDialog(_store, competition.Id, PdfPreviewDirectory).ShowDialog(this);
    });

    private Task SaveResultsPdf(bool overall = false) => ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition || (overall && _stages.Count < 2))
            return;

        var store = _store;
        try
        {
            using var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = overall ? "Зберегти підсумок у PDF" : "Зберегти результати в PDF",
                SuggestedFileName = overall ? $"Підсумок {competition.Date:yyyy-MM-dd}.pdf" : $"Результати {StageDateFileLabel(competition)}.pdf",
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
                var appearance = store.GetPdfAppearance(competition.Id);
                if (overall)
                {
                    var summary = store.GetOverallResults(competition.Id)
                        ?? throw new RegistrationException("Підсумок багатоденки недоступний.");
                    return OverallResultsPdf.Create(OverallResultsReport.From(summary), appearance);
                }

                var report = StageResultsReport.Load(store, competition.Id)
                    ?? throw new RegistrationException("Змагання вже немає в базі.");
                return ResultsPdf.Create(report, appearance);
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

    private async void ChangeOverallResults(object? sender, RoutedEventArgs e) => await EditOverallResults();

    private Task EditOverallResults() => ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition || _stages.Count < 2)
            return;

        var settings = _rootStore.GetOverallResultsSettings(competition.Id);
        var dialog = new OverallResultsDialog(settings);
        if (await dialog.ShowDialog<OverallResultsSettings?>(this) is { } updated && _event?.Id == competition.Id)
            _rootStore.SetOverallResultsSettings(competition.Id, updated);
    });

    private async void ChangeResultScoring(object? sender, RoutedEventArgs e) => await EditResultScoring();

    private Task EditResultScoring() => ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition)
            return;

        if (competition.Rogaine is { } rules)
        {
            var dialog = new RogaineRulesDialog(_store, competition.Id, rules, competition.IsTeamRogaine);
            if (await dialog.ShowDialog<RogaineRules?>(this) is { } updated && _event?.Id == competition.Id)
            {
                _event = competition with { Rogaine = updated };
                UpdateCourseSelection();
                if (ReadoutsPage.IsVisible)
                    RefreshJournal(competition.Id);
                if (ParticipantsPage.IsVisible)
                    RefreshParticipantReadouts();
            }
            return;
        }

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
