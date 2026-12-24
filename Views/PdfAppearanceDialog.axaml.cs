using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;
using PunchDesk.Reports;

namespace PunchDesk.Views;

public partial class PdfAppearanceDialog : Window
{
    private readonly EventStore _store;
    private readonly long _eventId;
    private readonly Func<DirectoryInfo> _previewRoot;
    private byte[]? _left;
    private byte[]? _right;
    private bool _busy;

    internal PdfAppearanceDialog(EventStore store, long eventId, Func<DirectoryInfo> previewRoot)
    {
        _store = store;
        _eventId = eventId;
        _previewRoot = previewRoot;
        InitializeComponent();
        var appearance = store.GetPdfAppearance(eventId);
        ChiefJudge.Text = appearance.ChiefJudge;
        Secretary.Text = appearance.Secretary;
        SetLogo(false, appearance.LeftLogo);
        SetLogo(true, appearance.RightLogo);
        Closing += (_, args) => args.Cancel = _busy;
        Closed += (_, _) =>
        {
            (LeftLogo.Source as Bitmap)?.Dispose();
            (RightLogo.Source as Bitmap)?.Dispose();
        };
    }

    private PdfAppearance Draft() => new(_left, _right, ChiefJudge.Text?.Trim() ?? "", Secretary.Text?.Trim() ?? "");

    private async void ChooseLogo(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Виберіть логотип",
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
            var bytes = await Task.Run(() => ProtocolLogo.ReadAsync(stream));
            SetLogo(IsRight(sender), bytes);
        }
    });

    private static bool IsRight(object? sender) => sender is Button { CommandParameter: "right" };

    private void RemoveLogo(object? sender, RoutedEventArgs e)
    {
        ShowError(null);
        SetLogo(IsRight(sender), null);
    }

    private void SetLogo(bool right, byte[]? data)
    {
        var image = right ? RightLogo : LeftLogo;
        var previous = image.Source as Bitmap;
        using var stream = data is null ? null : new MemoryStream(data);
        image.Source = stream is null ? null : new Bitmap(stream);
        previous?.Dispose();
        if (right)
            _right = data;
        else
            _left = data;
        (right ? RemoveRight : RemoveLeft).IsEnabled = data is not null;
    }

    private async void Preview(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var appearance = Draft();
        var bytes = await Task.Run(() =>
        {
            var report = StageResultsReport.Load(_store, _eventId)
                ?? throw new RegistrationException("Результати змагання вже недоступні.");
            return ResultsPdf.Create(report, appearance);
        });
        var folder = _previewRoot().CreateSubdirectory(Guid.NewGuid().ToString("N"));
        var path = Path.Combine(folder.FullName, "Оформлення протоколу.pdf");
        await File.WriteAllBytesAsync(path, bytes);
        using var file = await StorageProvider.TryGetFileFromPathAsync(path);
        if (file is null || !await Launcher.LaunchFileAsync(file))
            throw new IOException("Не вдалося відкрити PDF у системному переглядачі.");
    });

    private void Save(object? sender, RoutedEventArgs e)
    {
        if (_busy)
            return;
        try
        {
            _store.SavePdfAppearance(_eventId, Draft());
            Close();
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            ShowError(error.Message);
        }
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
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or InvalidDataException or RegistrationException or SqliteException or System.ComponentModel.Win32Exception)
        {
            ShowError(error.Message);
        }
        finally
        {
            _busy = false;
            Form.IsEnabled = true;
        }
    }

    private void ShowError(string? message)
    {
        Error.Text = message;
        Error.IsVisible = message is not null;
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close();
}
