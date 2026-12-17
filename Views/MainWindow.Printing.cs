using Avalonia.Controls;
using Avalonia.Interactivity;
using PunchDesk.Reports;

namespace PunchDesk.Views;

public partial class MainWindow
{
    private readonly IReceiptPrinter _receiptPrinter;
    private string? _receiptPrinterName;
    private ReceiptPrintout? _sampleReceipt;
    private bool _loadingReceiptPrinters;
    private bool _printingReceipt;

    private void InitializeReceiptPrinting()
    {
        _receiptPrinterName = _store.GetReceiptPrinter();
        UpdateReceiptPrinterControls();
    }

    private async void RefreshReceiptPrinters(object? sender, RoutedEventArgs e) => await LoadReceiptPrinters();

    private async Task LoadReceiptPrinters()
    {
        if (_loadingReceiptPrinters || !_receiptPrinter.IsSupported)
            return;

        _loadingReceiptPrinters = true;
        UpdateReceiptPrinterControls();
        try
        {
            var printers = await _receiptPrinter.GetPrinterNamesAsync();
            ReceiptPrinterPicker.ItemsSource = printers;
            ReceiptPrinterPicker.SelectedItem = printers.FirstOrDefault(printer => printer == _receiptPrinterName);
            ReceiptPrinterStatus.Text = _receiptPrinterName is not null && ReceiptPrinterPicker.SelectedItem is null
                ? $"Збережений принтер «{_receiptPrinterName}» зараз недоступний."
                : printers.Length == 0 ? "Системних принтерів не знайдено." : "";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ReceiptPrinterPicker.ItemsSource = null;
            ReceiptPrinterStatus.Text = $"Не вдалося отримати список принтерів. {error.Message}";
        }
        finally
        {
            _loadingReceiptPrinters = false;
            UpdateReceiptPrinterControls();
        }
    }

    private void ReceiptPrinterSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_loadingReceiptPrinters || ReceiptPrinterPicker.SelectedItem is not string printer || printer == _receiptPrinterName)
            return;

        if (Run(() => _store.SaveReceiptPrinter(printer)))
        {
            _receiptPrinterName = printer;
            ReceiptPrinterStatus.Text = "";
        }
        else
        {
            ReceiptPrinterPicker.SelectedItem = (ReceiptPrinterPicker.ItemsSource as string[])?.FirstOrDefault(name => name == _receiptPrinterName);
        }
        UpdateReceiptPrinterControls();
    }

    private async void PreviewReceipt(object? sender, RoutedEventArgs e) => await ShowRegistrationDialog(async () =>
    {
        var receipt = _sampleReceipt ??= SplitReceiptRenderer.Render(SplitReceipt.Sample());
        await new ReceiptPreviewDialog(receipt).ShowDialog(this);
    });

    private async void PrintTestReceipt(object? sender, RoutedEventArgs e)
    {
        if (_printingReceipt || _loadingReceiptPrinters || ReceiptPrinterPicker.SelectedItem is not string printer)
            return;

        _printingReceipt = true;
        UpdateReceiptPrinterControls();
        ReceiptPrinterStatus.Text = "Надсилання тестового чека…";
        try
        {
            var receipt = _sampleReceipt ??= SplitReceiptRenderer.Render(SplitReceipt.Sample());
            await _receiptPrinter.PrintAsync(printer, receipt);
            ReceiptPrinterStatus.Text = $"Тестовий чек передано в чергу «{printer}».";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ReceiptPrinterStatus.Text = $"Не вдалося надіслати тестовий чек. {error.Message}";
        }
        finally
        {
            _printingReceipt = false;
            UpdateReceiptPrinterControls();
        }
    }

    private void UpdateReceiptPrinterControls()
    {
        if (!_receiptPrinter.IsSupported)
            ReceiptPrinterStatus.Text = "Системний друк чеків доступний на macOS і Linux.";
        var canSelect = _receiptPrinter.IsSupported && !_loadingReceiptPrinters && !_printingReceipt;
        RefreshReceiptPrintersButton.IsEnabled = ReceiptPrinterPicker.IsEnabled = canSelect;
        PrintTestReceiptButton.IsEnabled = canSelect && ReceiptPrinterPicker.SelectedItem is string;
    }
}
