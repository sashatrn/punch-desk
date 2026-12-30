using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;
using PunchDesk.Reports;

namespace PunchDesk.Views;

public partial class ReceiptPreviewDialog : Window
{
    private readonly ReceiptPrintout _receipt;
    private readonly IReceiptPrinter? _printer;
    private readonly string? _printerName;
    private readonly Func<ReceiptPrintout>? _refreshReceipt;
    private readonly UsbReceiptProfile? _usbProfile;
    private Bitmap? _image;

    internal ReceiptPreviewDialog(ReceiptPrintout receipt, IReceiptPrinter? printer = null, string? printerName = null,
        Func<ReceiptPrintout>? refreshReceipt = null, UsbReceiptProfile? usbProfile = null)
    {
        _receipt = receipt;
        _printer = printer;
        _printerName = printerName;
        _refreshReceipt = refreshReceipt;
        _usbProfile = usbProfile;
        InitializeComponent();
        ShowReceipt(receipt);
        Closed += (_, _) => _image?.Dispose();

        if (printer is not null)
        {
            PrintReceiptButton.IsVisible = PrinterStatus.IsVisible = true;
            PrintReceiptButton.IsEnabled = printer.IsSupported && printerName is not null;
            PrinterStatus.Text = !printer.IsSupported ? "Системний друк чеків доступний на macOS і Linux."
                : printerName is null ? "Виберіть принтер у розділі «Налаштування → Друк сплітів»."
                : $"Принтер «{CupsReceiptPrinter.DisplayName(printerName)}»";
        }
    }

    private void ShowReceipt(ReceiptPrintout receipt)
    {
        using var preview = new MemoryStream(receipt.PreviewPng);
        var image = new Bitmap(preview);
        ReceiptImage.Width = receipt.WidthMm * 96 / 25.4;
        ReceiptImage.Source = image;
        _image?.Dispose();
        _image = image;
    }

    private async void PrintReceipt(object? sender, RoutedEventArgs e)
    {
        if (!PrintReceiptButton.IsEnabled || _printer is not { IsSupported: true } || _printerName is not { } printerName)
            return;

        PrintReceiptButton.IsEnabled = false;
        var printerLabel = CupsReceiptPrinter.DisplayName(printerName);
        PrinterStatus.Text = $"Надсилання чека до «{printerLabel}»…";
        try
        {
            var receipt = _refreshReceipt?.Invoke() ?? _receipt;
            if (_refreshReceipt is not null)
                ShowReceipt(receipt);
            var submission = await _printer.PrintAsync(printerName, receipt, _usbProfile);
            PrinterStatus.Text = submission switch
            {
                ReceiptSubmission.UsbQueued => $"Чек додано до USB-черги «{printerLabel}».",
                ReceiptSubmission.UsbSent => $"Чек надіслано через USB на «{printerLabel}».",
                _ => $"Чек передано в чергу «{printerLabel}»."
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or RegistrationException or SqliteException)
        {
            PrinterStatus.Text = $"Не вдалося надіслати чек до «{printerLabel}». {error.Message}";
        }
        finally
        {
            PrintReceiptButton.IsEnabled = true;
        }
    }

    private void ClosePreview(object? sender, RoutedEventArgs e) => Close();
}
