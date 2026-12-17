using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using PunchDesk.Reports;

namespace PunchDesk.Views;

public partial class ReceiptPreviewDialog : Window
{
    private readonly ReceiptPrintout _receipt;
    private readonly IReceiptPrinter? _printer;
    private readonly string? _printerName;

    internal ReceiptPreviewDialog(ReceiptPrintout receipt, IReceiptPrinter? printer = null, string? printerName = null)
    {
        _receipt = receipt;
        _printer = printer;
        _printerName = printerName;
        InitializeComponent();
        using var preview = new MemoryStream(receipt.PreviewPng);
        var image = new Bitmap(preview);
        ReceiptImage.Width = receipt.WidthMm * 96 / 25.4;
        ReceiptImage.Source = image;
        Closed += (_, _) => image.Dispose();

        if (printer is not null)
        {
            PrintReceiptButton.IsVisible = PrinterStatus.IsVisible = true;
            PrintReceiptButton.IsEnabled = printer.IsSupported && printerName is not null;
            PrinterStatus.Text = !printer.IsSupported ? "Системний друк чеків доступний на macOS і Linux."
                : printerName is null ? "Виберіть принтер у розділі «Налаштування → Друк сплітів»."
                : $"Принтер «{printerName}»";
        }
    }

    private async void PrintReceipt(object? sender, RoutedEventArgs e)
    {
        if (!PrintReceiptButton.IsEnabled || _printer is not { IsSupported: true } || _printerName is not { } printerName)
            return;

        PrintReceiptButton.IsEnabled = false;
        PrinterStatus.Text = $"Надсилання чека до «{printerName}»…";
        try
        {
            await _printer.PrintAsync(printerName, _receipt);
            PrinterStatus.Text = $"Чек передано в чергу «{printerName}».";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            PrinterStatus.Text = $"Не вдалося надіслати чек до «{printerName}». {error.Message}";
        }
        finally
        {
            PrintReceiptButton.IsEnabled = true;
        }
    }

    private void ClosePreview(object? sender, RoutedEventArgs e) => Close();
}
