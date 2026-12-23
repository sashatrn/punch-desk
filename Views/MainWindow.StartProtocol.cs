using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;
using PunchDesk.Reports;

namespace PunchDesk.Views;

public partial class MainWindow
{
    private IReadOnlyList<StartProtocolEntry> _startProtocolEntries = [];
    private DirectoryInfo? _startPdfPreviews;

    private void ShowStartProtocol(object? sender, RoutedEventArgs args)
    {
        if (_event is { } competition && Run(() => RefreshStartProtocol(competition.Id)))
            ShowSection(Section.StartProtocol);
    }

    private void RefreshStartProtocol(long eventId, long? select = null)
    {
        var protocol = _store.GetStartProtocol(eventId);
        _startProtocolEntries = protocol.Entries;
        AutomaticStartDrawButton.IsEnabled = ManualStartDrawButton.IsEnabled = _startProtocolEntries.Count > 0;
        ExportStartProtocolButton.IsEnabled = ExportStartProtocolXmlButton.IsEnabled = _startProtocolEntries.Count > 0;
        ApplyStartProtocolFilters(select);
        ShowStartConflicts(StartDraw.FindConflicts(protocol, [], protocol.ParallelLimit, protocol.SeparateSharedFirstControl));
    }

    private void ResetStartProtocol()
    {
        _startProtocolEntries = [];
        StartProtocolSearch.Clear();
        WithoutStartTime.IsChecked = false;
        ApplyStartProtocolFilters();
        ShowStartConflicts([]);
    }

    private void ApplyStartProtocolFilters(long? select = null)
    {
        var selectedId = select ?? (StartProtocolGrid.SelectedItem as StartProtocolEntry)?.ParticipantId;
        StartProtocolGrid.CancelEdit(DataGridEditingUnit.Row);
        ShowStartTimeError(null);

        var terms = StartProtocolSearch.Text?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? [];
        var withoutTime = WithoutStartTime.IsChecked == true;
        var visible = _startProtocolEntries
            .Where(entry => (!withoutTime || !entry.Time.HasValue) &&
                terms.All(term => entry.Participant.Contains(term, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(entry => !entry.Time.HasValue).ThenBy(entry => entry.Time)
            .ThenBy(entry => entry.Participant, StringComparer.CurrentCultureIgnoreCase).ToArray();
        StartProtocolGrid.ItemsSource = visible;
        if (visible.FirstOrDefault(entry => entry.ParticipantId == selectedId) is { } selected)
            StartProtocolGrid.SelectedItem = selected;

        var assigned = _startProtocolEntries.Count(entry => entry.Time.HasValue);
        StartProtocolSummary.Text = $"Старт призначено: {assigned} з {_startProtocolEntries.Count}" +
            (terms.Length > 0 || withoutTime ? $" · Показано: {visible.Length}" : "");
    }

    private void PrepareStartTimeEdit(object? sender, DataGridPreparingCellForEditEventArgs e)
    {
        ShowStartTimeError(null);
        if (e.EditingElement is TextBox editor)
            editor.SelectAll();
    }

    private void SaveStartTimeEdit(object? sender, DataGridCellEditEndingEventArgs e)
    {
        ShowStartTimeError(null);
        if (e.EditAction != DataGridEditAction.Commit || _event is not { } competition ||
            e.Row.DataContext is not StartProtocolEntry entry || e.EditingElement is not TextBox editor)
            return;

        if (!StartDraw.TryParseTime(editor.Text, out var time))
        {
            if (entry.Time.HasValue || !string.IsNullOrWhiteSpace(editor.Text))
                Reject("Вкажіть час старту у форматі ГГ:ХХ або ГГ:ХХ:СС.");
            return;
        }
        if (entry.Time == time)
            return;

        try
        {
            _store.SetParticipantStart(competition.Id, entry, time);
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            Reject(error.Message);
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (_event?.Id == competition.Id && StartProtocolPage.IsVisible)
                Run(() => RefreshStartProtocol(competition.Id, entry.ParticipantId));
        });

        void Reject(string message)
        {
            e.Cancel = true;
            ShowStartTimeError($"{entry.Participant} — {message}");
        }
    }

    private void ShowStartTimeError(string? message)
    {
        StartTimeError.Text = message;
        StartTimeError.IsVisible = message is not null;
    }

    private void ShowStartConflicts(IReadOnlyList<string> conflicts)
    {
        StartConflicts.ItemsSource = conflicts;
        StartConflictsPanel.IsVisible = conflicts.Count > 0;
    }

    private async void DrawStartsAutomatically(object? sender, RoutedEventArgs args) => await OpenStartDraw(automatic: true);

    private async void DrawStartsManually(object? sender, RoutedEventArgs args) => await OpenStartDraw(automatic: false);

    private async void ExportStartProtocol(object? sender, RoutedEventArgs args) => await ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition || !StartProtocolGrid.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true))
            return;

        var protocol = _store.GetStartProtocol(competition.Id);
        if (protocol.Entries.Count == 0)
            return;

        await new StartProtocolExportDialog(StageReport(competition), protocol, StartPdfPreviewDirectory, StageDateFileLabel(competition)).ShowDialog(this);
    });

    private async void ExportStartProtocolXml(object? sender, RoutedEventArgs args) => await ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition || !StartProtocolGrid.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true))
            return;

        var protocol = _store.GetStartProtocol(competition.Id);
        if (protocol.Entries.Count == 0)
            return;

        var report = StageReport(competition);
        try
        {
            using var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Зберегти стартовий протокол у форматі IOF XML",
                SuggestedFileName = $"Стартовий протокол {StageDateFileLabel(competition)}.xml",
                DefaultExtension = "xml",
                FileTypeChoices =
                [
                    new FilePickerFileType("IOF XML")
                    {
                        Patterns = ["*.xml"], MimeTypes = ["application/xml"], AppleUniformTypeIdentifiers = ["public.xml"]
                    }
                ],
                ShowOverwritePrompt = true
            });
            if (file is null || _event?.Id != competition.Id)
                return;

            var xml = IofStartList.Create(report, protocol);
            await using var output = await file.OpenWriteAsync();
            if (output.CanSeek)
                output.SetLength(0);
            await output.WriteAsync(xml);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            ShowError($"Не вдалося зберегти стартовий протокол у форматі IOF XML. {error.Message}");
        }
    });

    private DirectoryInfo StartPdfPreviewDirectory()
    {
        if (_startPdfPreviews is null)
        {
            var directory = Directory.CreateTempSubdirectory("punchdesk-start-pdf-");
            _startPdfPreviews = directory;
            Closed += (_, _) =>
            {
                try { directory.Delete(recursive: true); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            };
        }

        return _startPdfPreviews;
    }

    private Task OpenStartDraw(bool automatic) => ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition)
            return;

        var dialog = new StartDrawDialog(_store, competition, automatic);
        if (await dialog.ShowDialog<bool>(this) && _event?.Id == competition.Id)
            RefreshStartProtocol(competition.Id);
    });
}
