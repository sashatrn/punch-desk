using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using PunchDesk.Data;
using PunchDesk.LiveResults;
using PunchDesk.Reports;
using DiplomaSource = PunchDesk.Views.DiplomaExportDialog.Source;

namespace PunchDesk.Views;

public partial class MainWindow
{
    private LiveResultsServer? _resultsServer;
    private NativeMenuItem? _nativePdfAppearance;
    private bool _resultsWindowClosed;
    private (NativeMenuItem Open, NativeMenuItem Export, NativeMenuItem Awards, NativeMenuItem Diplomas, NativeMenuItem Scoring,
        NativeMenuItem Overall, NativeMenuItem ExportOverall)? _nativeResultsMenu;

    private NativeMenuItem CreateNativeResultsMenu()
    {
        var open = new NativeMenuItem("Відкрити живі результати");
        var export = new NativeMenuItem("Експортувати PDF…");
        var awards = new NativeMenuItem("Нагородний протокол PDF…");
        var diplomas = new NativeMenuItem("Дипломи PDF…");
        var scoring = new NativeMenuItem("Нарахування балів…");
        open.Click += async (_, _) => await OpenLiveResults();
        export.Click += async (_, _) => await SaveResultsPdf();
        awards.Click += async (_, _) => await ExportAwardsAsync();
        diplomas.Click += async (_, _) => await ExportDiplomasAsync();
        scoring.Click += async (_, _) => await EditResultScoring();
        var overall = new NativeMenuItem("Налаштувати підсумок…");
        var exportOverall = new NativeMenuItem("Експортувати підсумок PDF…");
        overall.Click += async (_, _) => await EditOverallResults();
        exportOverall.Click += async (_, _) => await SaveResultsPdf(overall: true);
        _nativeResultsMenu = (open, export, awards, diplomas, scoring, overall, exportOverall);
        return new NativeMenuItem("Результати")
        {
            Menu = new NativeMenu { open, export, awards, diplomas, scoring, overall, exportOverall }
        };
    }

    private void UpdateResultsMenu(bool enabled)
    {
        OpenLiveResultsMenu.IsEnabled = ExportResultsPdfMenu.IsEnabled = ExportAwardsMenu.IsEnabled = ExportDiplomasMenu.IsEnabled = enabled;
        var showScoring = _event?.IsRelay != true;
        ResultScoringMenu.IsEnabled = enabled && showScoring;
        ResultScoringMenu.IsVisible = showScoring;
        var scoringHeader = _event switch
        {
            { IsTeamRogaine: true } => "Правила командного рогейну…",
            { Rogaine: not null } => "Правила рогейну…",
            _ => "Нарахування балів…"
        };
        ResultScoringMenu.Header = scoringHeader;
        if (_nativeResultsMenu is { } native)
        {
            native.Open.IsEnabled = native.Export.IsEnabled = native.Awards.IsEnabled = native.Diplomas.IsEnabled = enabled;
            native.Scoring.IsEnabled = enabled && showScoring;
            native.Scoring.IsVisible = showScoring;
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

    private async void ExportAwards(object? sender, RoutedEventArgs e) => await ExportAwardsAsync();

    private Task ExportAwardsAsync() => ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition)
            return;

        var store = _store;
        var hasOverall = _stages.Count > 1;
        var stageLabel = StageDateFileLabel(competition);
        var stageName = hasOverall ? _stage?.DisplayName ?? "Поточний етап" : "Результати змагання";
        var (available, saved) = await Task.Run(() =>
            (GetAwardsGroups(store, competition, LoadStage()), store.GetAwardsGroupOrder(competition.Id)));
        if (_event?.Id != competition.Id || _store != store)
            return;

        var sources = new List<AwardsProtocolDialog.Source>
        {
            new(stageName, $"Нагородний протокол {stageLabel}.pdf",
                order => ResultsPdf.CreateAwards(LoadStage(), order, store.GetPdfAppearance(competition.Id)),
                available.ClubCategories.Count > 0)
        };
        if (hasOverall)
            sources.Add(new("Підсумок багатоденки", $"Нагородний протокол підсумку {competition.Date:yyyy-MM-dd}.pdf", order =>
            {
                var summary = store.GetOverallResults(competition.Id)
                    ?? throw new RegistrationException("Підсумок багатоденки недоступний.");
                return OverallResultsPdf.CreateAwards(OverallResultsReport.From(summary), order, store.GetPdfAppearance(competition.Id));
            }));

        await new AwardsProtocolDialog(store, competition.Id, PdfPreviewDirectory, sources, available, saved).ShowDialog(this);

        StageResultsReport LoadStage() => StageResultsReport.Load(store, competition.Id)
            ?? throw new RegistrationException("Результати змагання вже недоступні.");
    });

    private static AwardsGroupOrder GetAwardsGroups(EventStore store, Competition competition, StageResultsReport report)
    {
        var names = competition.IsRelay ? store.GetRelayGroups(competition.Id).Select(group => group.Name)
            : store.GetClasses(competition.Id).Select(group => group.Name);
        return new AwardsGroupOrder(report.Groups.Select(group => group.Name).Concat(names)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase).ToArray(),
            report.TeamCategoryNames.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private async void ExportDiplomas(object? sender, RoutedEventArgs e) => await ExportDiplomasAsync();

    private Task ExportDiplomasAsync() => ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition)
            return;

        var store = _store;
        var stageLabel = StageDateFileLabel(competition);
        var hasOverall = _stages.Count > 1;
        var stageSource = hasOverall ? _stage?.DisplayName ?? "Поточний етап" : "Результати змагання";
        var (showTeamResults, settings, order) = await Task.Run(() =>
        {
            var report = LoadStage();
            var available = GetAwardsGroups(store, competition, report);
            return (report.ShowTeamResults, store.GetDiplomaSettings(competition.Id),
                AwardsProtocol.ApplyOrder(available, store.GetAwardsGroupOrder(competition.Id)));
        });
        if (_event?.Id != competition.Id || _store != store)
            return;

        var sources = new List<DiplomaSource>
        {
            new(stageSource, $"Дипломи {stageLabel}.pdf",
                layout => DiplomaResults.ForStage(LoadStage(), order, layout.OnePerTeam))
        };
        if (showTeamResults)
            sources.Add(new DiplomaSource("Командний залік клубів", $"Дипломи команд {stageLabel}.pdf",
                _ => DiplomaResults.ForClubs(LoadStage(), order)));
        if (hasOverall)
            sources.Add(new DiplomaSource("Підсумок багатоденки", $"Дипломи підсумку {competition.Date:yyyy-MM-dd}.pdf",
                _ =>
                {
                    var summary = store.GetOverallResults(competition.Id)
                        ?? throw new RegistrationException("Підсумок багатоденки недоступний.");
                    return DiplomaResults.ForOverall(OverallResultsReport.From(summary), order);
                }));
        await new DiplomaExportDialog(sources, PdfPreviewDirectory, settings,
            updated => store.SaveDiplomaSettings(competition.Id, updated)).ShowDialog(this);

        StageResultsReport LoadStage() => StageResultsReport.Load(store, competition.Id)
            ?? throw new RegistrationException("Результати змагання вже недоступні.");
    });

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
        var dialog = new OverallResultsDialog(settings, _rootStore.GetScoringLibrary());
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

        if (await new ResultScoringDialog(_store, competition).ShowDialog<bool>(this) && _event?.Id == competition.Id)
            RefreshClassList();
    });
}
