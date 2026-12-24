using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using PunchDesk.Data;
using PunchDesk.Reports;

namespace PunchDesk.Views;

public partial class StartProtocolExportDialog : Window
{
    private readonly Competition _competition;
    private readonly StartProtocol _protocol;
    private readonly Func<DirectoryInfo> _previewRoot;
    private readonly string _dateFileLabel;
    private readonly PdfAppearance? _appearance;
    private readonly Dictionary<StartProtocolFormat, byte[]> _pdfs = [];
    private readonly Dictionary<StartProtocolFormat, string> _previewPaths = [];
    private DirectoryInfo? _previewFolder;
    private bool _busy;

    internal StartProtocolExportDialog(Competition competition, StartProtocol protocol, Func<DirectoryInfo> previewRoot,
        string? dateFileLabel = null, PdfAppearance? appearance = null)
    {
        _competition = competition;
        _protocol = protocol;
        _previewRoot = previewRoot;
        _dateFileLabel = dateFileLabel ?? $"{competition.Date:yyyy-MM-dd}";
        _appearance = appearance;
        InitializeComponent();

        Summary.Text = $"Учасників: {protocol.Entries.Count} · Без стартового часу: {protocol.Entries.Count(entry => !entry.Time.HasValue)}";
        var conflicts = StartDraw.FindConflicts(protocol, [], protocol.ParallelLimit, protocol.SeparateSharedFirstControl);
        Conflicts.ItemsSource = conflicts;
        ConflictsPanel.IsVisible = conflicts.Count > 0;
        MinuteProtocol.IsCheckedChanged += (_, _) => UpdateButtons();
        GroupProtocol.IsCheckedChanged += (_, _) => UpdateButtons();
        ClubProtocol.IsCheckedChanged += (_, _) => UpdateButtons();
        Closing += (_, args) => args.Cancel = _busy;
        UpdateButtons();
    }

    private IEnumerable<StartProtocolFormat> SelectedFormats()
    {
        if (MinuteProtocol.IsChecked == true)
            yield return StartProtocolFormat.Minute;
        if (GroupProtocol.IsChecked == true)
            yield return StartProtocolFormat.Group;
        if (ClubProtocol.IsChecked == true)
            yield return StartProtocolFormat.Club;
    }

    private void UpdateButtons()
    {
        ProtocolOptions.IsEnabled = CloseButton.IsEnabled = !_busy;
        SaveButton.IsEnabled = !_busy && SelectedFormats().Any();
    }

    private async void PreviewPdf(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { CommandParameter: StartProtocolFormat format })
            return;

        await RunExport(async () =>
        {
            if (!_previewPaths.TryGetValue(format, out var path) || !File.Exists(path))
            {
                _previewFolder ??= _previewRoot().CreateSubdirectory(Guid.NewGuid().ToString("N"));
                _previewPaths[format] = path = await SaveNewPdf(_previewFolder.FullName, FileStem(format), await GetPdf(format));
            }

            using var file = await StorageProvider.TryGetFileFromPathAsync(path);
            if (file is null || !await Launcher.LaunchFileAsync(file))
                throw new IOException("Не вдалося відкрити PDF у системному переглядачі.");
        });
    }

    private async void SavePdfs(object? sender, RoutedEventArgs args) => await RunExport(async () =>
    {
        var formats = SelectedFormats().ToArray();
        if (formats.Length == 0)
            return;

        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Виберіть папку для PDF" });
        if (folders.FirstOrDefault() is not { } folder)
            return;

        using (folder)
        {
            var directory = folder.TryGetLocalPath() ?? throw new IOException("Виберіть папку на локальному диску.");
            var saved = new List<string>();
            foreach (var format in formats)
            {
                var path = await SaveNewPdf(directory, FileStem(format), await GetPdf(format));
                saved.Add(Path.GetFileName(path));
                ShowStatus($"Збережено {saved.Count} з {formats.Length}: {string.Join(", ", saved)}");
            }
        }
    });

    internal static async Task<string> SaveNewPdf(string folder, string stem, byte[] pdf)
    {
        var temporary = Path.Combine(folder, $".punchdesk-{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(temporary, pdf);
            for (var number = 1; ; number++)
            {
                var name = number == 1 ? $"{stem}.pdf" : $"{stem} ({number}).pdf";
                var destination = Path.Combine(folder, name);
                try
                {
                    File.Move(temporary, destination);
                    return destination;
                }
                catch (IOException) when (File.Exists(destination) || Directory.Exists(destination))
                {
                    // Keep any existing file and try the next name.
                }
            }
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private async Task<byte[]> GetPdf(StartProtocolFormat format)
    {
        if (!_pdfs.TryGetValue(format, out var pdf))
            _pdfs[format] = pdf = await Task.Run(() => StartProtocolPdf.Create(_competition, _protocol, format, _appearance));
        return pdf;
    }

    private string FileStem(StartProtocolFormat format) => $"Стартовий протокол - {StartProtocolPdf.Label(format)} {_dateFileLabel}";

    private async Task RunExport(Func<Task> operation)
    {
        if (_busy)
            return;

        _busy = true;
        UpdateButtons();
        ShowStatus(null);
        try
        {
            await operation();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            var progress = ExportStatus.IsVisible ? ExportStatus.Text + "\n" : "";
            ShowStatus(progress + error.Message, isError: true);
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private void ShowStatus(string? text, bool isError = false)
    {
        ExportStatus.Text = text;
        ExportStatus.Classes.Set("error", isError);
        ExportStatus.IsVisible = text is not null;
    }

    private void CloseExport(object? sender, RoutedEventArgs args) => Close();
}
