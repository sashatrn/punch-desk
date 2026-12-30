using Avalonia.Controls;
using Avalonia.Interactivity;
using PunchDesk.Data;
using PunchDesk.Reports;

namespace PunchDesk.Views;

internal sealed record ReceiptPrinterOption(string Id, string Label);

public partial class MainWindow
{
    private readonly IReceiptPrinter _receiptPrinter;
    private readonly TimeProvider _receiptClock;
    private ReceiptPrintPreferences _receiptPrintPreferences = new();
    private ReceiptPrintout? _sampleReceipt;
    private bool _loadingReceiptPrinters;
    private bool _printingReceipt;

    private void InitializeReceiptPrinting()
    {
        _receiptPrintPreferences = _store.GetReceiptPrintPreferences();
        AutomaticReceiptPrintEnabled.IsChecked = _receiptPrintPreferences.AutoPrint;
        AutomaticReceiptPrintEnabled.IsCheckedChanged += (_, _) => SaveAutomaticReceiptPrinting();
        ReceiptStandingsEnabled.IsChecked = _receiptPrintPreferences.IncludeStandings;
        ReceiptStandingsEnabled.IsCheckedChanged += (_, _) => SaveReceiptStandings();
        InitializeAutomaticReceiptQueue();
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
            var printers = (await _receiptPrinter.GetPrinterNamesAsync())
                .Select(id => new ReceiptPrinterOption(id, CupsReceiptPrinter.DisplayName(id))).ToArray();
            ReceiptPrinterPicker.ItemsSource = printers;
            var savedPrinter = _receiptPrintPreferences.PrinterName;
            ReceiptPrinterPicker.SelectedItem = printers.FirstOrDefault(printer => printer.Id == savedPrinter);
            ReceiptPrinterStatus.Text = savedPrinter is not null && ReceiptPrinterPicker.SelectedItem is null
                ? $"Збережений принтер «{CupsReceiptPrinter.DisplayName(savedPrinter)}» зараз недоступний."
                : printers.Length == 0 ? "Принтерів не знайдено." : "";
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
        if (_loadingReceiptPrinters || ReceiptPrinterPicker.SelectedItem is not ReceiptPrinterOption { Id: var printer }
            || printer == _receiptPrintPreferences.PrinterName)
            return;

        if (Run(() => _store.SaveReceiptPrinter(printer)))
        {
            _receiptPrintPreferences = _receiptPrintPreferences with { PrinterName = printer };
            ReceiptPrinterStatus.Text = "";
        }
        else
        {
            ReceiptPrinterPicker.SelectedItem = (ReceiptPrinterPicker.ItemsSource as ReceiptPrinterOption[])?
                .FirstOrDefault(option => option.Id == _receiptPrintPreferences.PrinterName);
        }
        UpdateReceiptPrinterControls();
    }

    private void SaveAutomaticReceiptPrinting()
    {
        var enabled = AutomaticReceiptPrintEnabled.IsChecked == true;
        if (enabled == _receiptPrintPreferences.AutoPrint)
            return;

        if (Run(() => _store.SetReceiptAutoPrint(enabled)))
            _receiptPrintPreferences = _receiptPrintPreferences with { AutoPrint = enabled };
        else
            AutomaticReceiptPrintEnabled.IsChecked = _receiptPrintPreferences.AutoPrint;
    }

    private void SaveReceiptStandings()
    {
        var enabled = ReceiptStandingsEnabled.IsChecked == true;
        if (enabled == _receiptPrintPreferences.IncludeStandings)
            return;

        if (Run(() => _store.SetReceiptStandings(enabled)))
        {
            _receiptPrintPreferences = _receiptPrintPreferences with { IncludeStandings = enabled };
            _sampleReceipt = null;
        }
        else
            ReceiptStandingsEnabled.IsChecked = _receiptPrintPreferences.IncludeStandings;
    }

    private ReceiptPrintout GetSampleReceipt() => _sampleReceipt ??=
        SplitReceiptRenderer.Render(SplitReceipt.Sample(_receiptPrintPreferences.IncludeStandings));

    private async void PreviewReceipt(object? sender, RoutedEventArgs e) => await ShowRegistrationDialog(async () =>
    {
        await new ReceiptPreviewDialog(GetSampleReceipt()).ShowDialog(this);
    });

    private async void PrintJournalSplits(object? sender, RoutedEventArgs e)
    {
        if (ReadoutsPage.IsVisible && ReadoutsGrid.SelectedItem is ReadoutListRow row)
            await PreviewReadoutReceipt(row.Readout);
    }

    private async void PrintParticipantSplits(object? sender, RoutedEventArgs e)
    {
        if (ParticipantsPage.IsVisible && ParticipantReadoutPanel.IsVisible && ParticipantsGrid.SelectedItem is ParticipantRow participant &&
            ParticipantReadoutHistory.SelectedItem is ReadoutListRow row && row.Readout.ParticipantId == participant.Id)
            await PreviewReadoutReceipt(row.Readout);
    }

    private Task PreviewReadoutReceipt(CardReadout selected)
    {
        if (_event is not { } competition || selected.IsDeleted || !selected.ParticipantId.HasValue)
            return Task.CompletedTask;

        return ShowRegistrationDialog(async () =>
        {
            var includeStandings = _receiptPrintPreferences.IncludeStandings;
            await new ReceiptPreviewDialog(Render(), _receiptPrinter, _receiptPrintPreferences.PrinterName,
                includeStandings ? Render : null).ShowDialog(this);

            ReceiptPrintout Render()
            {
                var readout = _store.GetReadout(competition.Id, selected.Id);
                if (readout is null || readout.ParticipantId != selected.ParticipantId)
                    throw new RegistrationException("Зчитку змінено або видалено. Оновіть вибір у журналі.");
                return RenderReadoutReceipt(_store, StageReport(competition), readout, _courses, includeStandings);
            }
        });
    }

    private ReceiptPrintout RenderReadoutReceipt(EventStore store, Competition competition, CardReadout readout, IReadOnlyList<Course> courses,
        bool includeStandings)
    {
        if (competition.IsRelay)
            readout = store.WithRelayStart(competition.Id, readout);
        var course = courses.FirstOrDefault(course => course.Id == readout.CourseId);
        var punches = store.GetReadoutPunches(competition.Id, readout.Id);
        var receipt = SplitReceipt.From(competition, readout, course, punches, store.GetReceiptControlPoints(competition.Id));
        if (includeStandings && readout.ParticipantId is { } participantId)
        {
            var asOf = _receiptClock.GetLocalNow();
            if (store.GetParticipantGroupResults(competition.Id, participantId) is { } group)
                receipt = receipt with { Standings = SplitReceipt.CurrentStandings.From(group, participantId, asOf) };
        }
        return SplitReceiptRenderer.Render(receipt);
    }

    private async void PrintTestReceipt(object? sender, RoutedEventArgs e)
    {
        if (_printingReceipt || _loadingReceiptPrinters || ReceiptPrinterPicker.SelectedItem is not ReceiptPrinterOption printer)
            return;

        _printingReceipt = true;
        UpdateReceiptPrinterControls();
        ReceiptPrinterStatus.Text = "Надсилання тестового чека…";
        try
        {
            await _receiptPrinter.PrintAsync(printer.Id, GetSampleReceipt());
            ReceiptPrinterStatus.Text = CupsReceiptPrinter.IsUsb(printer.Id)
                ? $"Тестовий чек надіслано через USB на «{printer.Label}»."
                : $"Тестовий чек передано в чергу «{printer.Label}».";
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
        PrintTestReceiptButton.IsEnabled = canSelect && ReceiptPrinterPicker.SelectedItem is ReceiptPrinterOption;
        AutomaticReceiptPrintEnabled.IsEnabled = _receiptPrinter.IsSupported && _receiptPrintPreferences.PrinterName is not null;
    }
}
