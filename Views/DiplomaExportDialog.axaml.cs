using System.Globalization;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using PdfSharp;
using PunchDesk.Data;
using PunchDesk.Reports;

namespace PunchDesk.Views;

public partial class DiplomaExportDialog : Window
{
    internal sealed record Source(string Label, string FileName, Func<DiplomaLayout, IReadOnlyList<DiplomaEntry>> Load);

    private static readonly DiplomaEntry Example = new("Коваль Ірина", "Компас", "Ж21", 1);
    private static readonly string[] Alignments = ["left", "center", "right"];
    private static readonly LayoutField[] Fields =
    [
        new("ПІБ", layout => layout.ParticipantName, (layout, field) => layout with { ParticipantName = field }),
        new("Команда / клуб", layout => layout.TeamName, (layout, field) => layout with { TeamName = field }, IsTeam: true),
        new("Група", layout => layout.ClassName, (layout, field) => layout with { ClassName = field }),
        new("Місце", layout => layout.Place, (layout, field) => layout with { Place = field })
    ];

    private readonly IReadOnlyList<Source> _sources;
    private readonly Func<DirectoryInfo> _previewDirectory;
    private readonly Action<DiplomaSettings> _saveSettings;
    private readonly DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private DiplomaSettings _settings;
    private DiplomaSettings _savedSettings;
    private Bitmap? _preview;
    private string? _importName;
    private string? _inputError;
    private bool _loadingField;
    private bool _refreshingPreview;
    private bool _closed;
    private int _previewRevision;
    private bool _busy;

    internal DiplomaExportDialog(IReadOnlyList<Source> sources, Func<DirectoryInfo> previewDirectory,
        DiplomaSettings settings, Action<DiplomaSettings> saveSettings)
    {
        _sources = sources;
        _previewDirectory = previewDirectory;
        _settings = _savedSettings = settings;
        _saveSettings = saveSettings;
        InitializeComponent();
        ResultSource.ItemsSource = sources.Select(source => source.Label).ToArray();
        ResultSource.SelectedIndex = 0;
        FieldSelector.ItemsSource = Fields.Select(field => field.Label).ToArray();
        FieldSelector.SelectedIndex = 0;
        LoadField();
        UpdateForm();

        FieldSelector.SelectionChanged += (_, _) => LoadField();
        FieldAlign.SelectionChanged += (_, _) => UpdateField();
        FieldEnabled.IsCheckedChanged += (_, _) => UpdateField();
        TeamWithoutParticipant.IsCheckedChanged += (_, _) => UpdateField();
        foreach (var input in new[] { FieldX, FieldY, FieldWidth, FieldSize })
            input.TextChanged += (_, _) => UpdateField();
        ResultSource.SelectionChanged += (_, _) => QueuePreview();
        PreviewExample.IsCheckedChanged += (_, _) => QueuePreview();
        _previewTimer.Tick += RefreshPreview;
        Opened += (_, _) => QueuePreview();
        Closing += (_, args) => args.Cancel = _busy;
        Closed += (_, _) =>
        {
            _closed = true;
            _previewTimer.Stop();
            SetPreview(null);
        };
    }

    private void LoadField()
    {
        if (FieldSelector.SelectedIndex < 0)
            return;

        var editor = Fields[FieldSelector.SelectedIndex];
        var field = editor.Get(_settings.Layout);
        _loadingField = true;
        try
        {
            FieldX.Text = Format(field.X);
            FieldY.Text = Format(field.Y);
            FieldWidth.Text = Format(field.Width);
            FieldSize.Text = Format(field.FontSize);
            FieldAlign.SelectedIndex = Array.IndexOf(Alignments, field.Align);
            FieldEnabled.IsChecked = field.Enabled;
            TeamWithoutParticipant.IsVisible = editor.IsTeam;
            TeamWithoutParticipant.IsChecked = _settings.Layout.ShowTeamNameWithoutParticipant;
        }
        finally
        {
            _loadingField = false;
        }
        if (_inputError is not null)
        {
            _inputError = null;
            UpdateForm();
            QueuePreview();
        }
    }

    private void UpdateField()
    {
        if (_loadingField || FieldSelector.SelectedIndex < 0 || FieldAlign.SelectedIndex < 0)
            return;

        var editor = Fields[FieldSelector.SelectedIndex];
        var layout = _settings.Layout;
        if (!TryRead(FieldX, 0, 5080, out var x) || !TryRead(FieldY, 0, 5080, out var y)
            || !TryRead(FieldWidth, 0.1, 5080, out var width) || !TryRead(FieldSize, 0.1, 1000, out var size))
        {
            _inputError = "Введіть коректні координати, ширину та розмір шрифту.";
        }
        else
        {
            _inputError = null;
            var field = editor.Get(layout) with
            {
                X = x, Y = y, Width = width, FontSize = size,
                Align = Alignments[FieldAlign.SelectedIndex], Enabled = FieldEnabled.IsChecked == true
            };
            _settings = _settings with
            {
                Layout = editor.Set(layout, field) with { ShowTeamNameWithoutParticipant = TeamWithoutParticipant.IsChecked == true }
            };
        }
        ShowError(null);
        UpdateForm();
        QueuePreview();
    }

    private static string Format(double value) => value.ToString(CultureInfo.CurrentCulture);

    private static bool TryRead(TextBox input, double min, double max, out double value) =>
        double.TryParse(input.Text?.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
        && value >= min && value <= max;

    private string? GetLayoutError()
    {
        if (_inputError is not null)
            return _inputError;

        var layout = _settings.Layout;
        foreach (var editor in Fields)
        {
            var field = editor.Get(layout);
            if (field.Enabled && (field.X + field.Width > layout.Width + 0.0001 || field.Y > layout.Height))
                return $"Поле «{editor.Label}» виходить за межі аркуша.";
        }
        return null;
    }

    private void UpdateForm()
    {
        var error = GetLayoutError();
        FieldError.Text = error;
        FieldError.IsVisible = error is not null;
        SavePdfButton.IsEnabled = OpenPreviewButton.IsEnabled = error is null;
        SaveLayoutButton.IsEnabled = error is null && _settings != _savedSettings;
        ResetLayoutButton.IsEnabled = _settings.Layout != DiplomaLayout.Default || _inputError is not null;
        RemoveBackgroundButton.IsEnabled = _settings.Background is not null;
        BackgroundName.Text = _settings.BackgroundName ?? "Написи для готового бланка";
        var layout = _settings.Layout;
        LayoutName.Text = $"{_importName ?? "Аркуш"} · {Format(layout.Width)} × {Format(layout.Height)} мм";
    }

    private void QueuePreview()
    {
        _previewRevision++;
        _previewTimer.Stop();
        if (!_refreshingPreview)
            _previewTimer.Start();
    }

    private async void RefreshPreview(object? sender, EventArgs e)
    {
        _previewTimer.Stop();
        if (GetLayoutError() is not null || ResultSource.SelectedIndex < 0)
        {
            SetPreview(null);
            PreviewStatus.Text = "Виправте параметри поля для перегляду.";
            return;
        }

        var source = _sources[ResultSource.SelectedIndex];
        var settings = _settings;
        var useExample = PreviewExample.IsChecked == true;
        var revision = _previewRevision;
        _refreshingPreview = true;
        try
        {
            var (bytes, status) = await Task.Run(() =>
            {
                var preview = SelectPreview(source, settings.Layout, useExample);
                return (DiplomasPdf.CreatePreview(preview.Entry, settings.Layout, settings.Background), preview.Status);
            });
            if (!_closed && revision == _previewRevision)
            {
                using var stream = new MemoryStream(bytes);
                SetPreview(new Bitmap(stream));
                PreviewStatus.Text = status;
            }
        }
        catch (Exception error) when (IsDiplomaError(error))
        {
            if (!_closed && revision == _previewRevision)
            {
                SetPreview(null);
                PreviewStatus.Text = error.Message;
            }
        }
        finally
        {
            _refreshingPreview = false;
            if (!_closed && revision != _previewRevision)
                _previewTimer.Start();
        }
    }

    private void SetPreview(Bitmap? bitmap)
    {
        DiplomaPreview.Source = bitmap;
        _preview?.Dispose();
        _preview = bitmap;
    }

    private async void ChooseLayout(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Виберіть файл із макетом дипломів",
            FileTypeFilter = [new FilePickerFileType("JSON") { Patterns = ["*.json"], MimeTypes = ["application/json"] }]
        });
        if (files.FirstOrDefault() is not { } file)
            return;

        using (file)
        await using (var stream = await file.OpenReadAsync())
        {
            _settings = _settings with { Layout = await DiplomaLayout.ReadAsync(stream) };
            _importName = file.Name;
            LoadField();
            UpdateForm();
            QueuePreview();
        }
    });

    private void ResetLayout(object? sender, RoutedEventArgs e)
    {
        _settings = _settings with { Layout = DiplomaLayout.Default };
        _importName = null;
        LoadField();
        UpdateForm();
        QueuePreview();
        ShowError(null);
    }

    private async void SaveLayout(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var settings = _settings;
        await Task.Run(() => _saveSettings(settings));
        _savedSettings = settings;
        UpdateForm();
        LayoutName.Text += " · збережено";
    });

    private async void ChooseBackground(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Виберіть фон диплома",
            FileTypeFilter =
            [
                new FilePickerFileType("Зображення PNG або JPEG")
                {
                    Patterns = ["*.png", "*.jpg", "*.jpeg"],
                    MimeTypes = ["image/png", "image/jpeg"],
                    AppleUniformTypeIdentifiers = ["public.png", "public.jpeg"]
                }
            ]
        });
        if (files.FirstOrDefault() is not { } file)
            return;

        using (file)
        await using (var stream = await file.OpenReadAsync())
        {
            _settings = _settings with
            {
                Background = await Task.Run(() => DiplomaBackground.ReadAsync(stream)), BackgroundName = file.Name
            };
            UpdateForm();
            QueuePreview();
        }
    });

    private void RemoveBackground(object? sender, RoutedEventArgs e)
    {
        _settings = _settings with { Background = null, BackgroundName = null };
        UpdateForm();
        QueuePreview();
        ShowError(null);
    }

    private async void Preview(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var bytes = await CreatePdfAsync(preview: true);
        var directory = _previewDirectory().CreateSubdirectory(Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory.FullName, "Диплом призера.pdf");
        await File.WriteAllBytesAsync(path, bytes);
        using var file = await StorageProvider.TryGetFileFromPathAsync(path);
        if (file is null || !await Launcher.LaunchFileAsync(file))
            throw new IOException("Не вдалося відкрити PDF у системному переглядачі.");
    });

    private async void Save(object? sender, RoutedEventArgs e)
    {
        var saved = false;
        await RunAsync(async () =>
        {
            var source = _sources[ResultSource.SelectedIndex];
            var bytes = await CreatePdfAsync(preview: false);
            using var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Зберегти дипломи в PDF",
                SuggestedFileName = source.FileName,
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
            if (file is null)
                return;

            await using (var output = await file.OpenWriteAsync())
            {
                if (output.CanSeek)
                    output.SetLength(0);
                await output.WriteAsync(bytes);
            }
            saved = true;
        });
        if (saved)
            Close();
    }

    private Task<byte[]> CreatePdfAsync(bool preview)
    {
        var source = _sources[ResultSource.SelectedIndex];
        var settings = _settings;
        var useExample = PreviewExample.IsChecked == true;
        return Task.Run(() =>
        {
            var entries = preview ? [SelectPreview(source, settings.Layout, useExample).Entry] : source.Load(settings.Layout);
            return DiplomasPdf.Create(entries, settings.Layout, settings.Background);
        });
    }

    private static (DiplomaEntry Entry, string Status) SelectPreview(Source source, DiplomaLayout layout, bool useExample)
    {
        if (useExample)
            return (Example, "Приклад із тестовими даними.");
        return source.Load(layout).FirstOrDefault() is { } first
            ? (first, "Перший диплом вибраного заліку.")
            : (Example, "У цьому заліку ще немає призерів. Показано приклад.");
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (_busy)
            return;
        _busy = true;
        Form.IsEnabled = false;
        ShowError(null);
        try
        {
            await action();
        }
        catch (JsonException)
        {
            ShowError("Не вдалося прочитати JSON із макетом дипломів.");
        }
        catch (Exception error) when (IsDiplomaError(error))
        {
            ShowError(error.Message);
        }
        finally
        {
            _busy = false;
            Form.IsEnabled = true;
        }
    }

    private static bool IsDiplomaError(Exception error) => error is IOException or UnauthorizedAccessException
        or InvalidOperationException or InvalidDataException or ArgumentException or RegistrationException
        or SqliteException or PdfSharpException or NotSupportedException or System.ComponentModel.Win32Exception;

    private void ShowError(string? message)
    {
        Error.Text = message;
        Error.IsVisible = message is not null;
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close();

    private sealed record LayoutField(string Label, Func<DiplomaLayout, DiplomaField> Get,
        Func<DiplomaLayout, DiplomaField, DiplomaLayout> Set, bool IsTeam = false);
}
