using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PunchDesk.Data;
using PunchDesk.Reports;

namespace PunchDesk.Views;

internal sealed record ReceiptPrinterOption(string Id, string Label);

public partial class MainWindow
{
    private readonly IReceiptPrinter _receiptPrinter;
    private readonly TimeProvider _receiptClock;
    private ReceiptPrintPreferences _receiptPrintPreferences = new();
    private UsbReceiptProfile? _usbReceiptProfile;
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
        UsbReceiptWidth.Minimum = UsbReceiptProfile.MinWidth;
        UsbReceiptWidth.Maximum = UsbReceiptProfile.MaxWidth;
        UsbReceiptQueueEnabled.IsChecked = _receiptPrintPreferences.QueueUsb;
        UsbReceiptQueueEnabled.IsCheckedChanged += (_, _) => SaveUsbQueueEnabled();
        LoadUsbReceiptProfile(FindUsbReceiptProfile(_receiptPrintPreferences.PrinterName));
        if (_receiptPrinter is CupsReceiptPrinter cups)
        {
            cups.SetUsbQueueEnabled(_receiptPrintPreferences.QueueUsb);
            cups.QueuedPrintFailed += ShowUsbQueueFailure;
            Closed += (_, _) =>
            {
                cups.QueuedPrintFailed -= ShowUsbQueueFailure;
                cups.Dispose();
            };
        }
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
            var printers = await _receiptPrinter.GetPrinterNamesAsync();
            SetReceiptPrinterOptions(printers);
            var savedPrinter = _receiptPrintPreferences.PrinterName;
            ReceiptPrinterStatus.Text = savedPrinter is not null && !printers.Contains(savedPrinter, StringComparer.Ordinal)
                ? $"Збережений принтер «{CupsReceiptPrinter.DisplayName(savedPrinter)}» зараз недоступний."
                : printers.Length == 0 ? "Принтерів не знайдено." : "";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SetReceiptPrinterOptions([]);
            ReceiptPrinterStatus.Text = $"Не вдалося отримати список принтерів. {error.Message}";
        }
        finally
        {
            _loadingReceiptPrinters = false;
            UpdateReceiptPrinterControls();
        }
    }

    private void SetReceiptPrinterOptions(string[] online)
    {
        var saved = _receiptPrintPreferences.PrinterName;
        var printers = saved is not null && CupsReceiptPrinter.IsUsb(saved) && !online.Contains(saved, StringComparer.Ordinal)
            ? online.Append(saved) : online;
        var options = printers.Select(id => new ReceiptPrinterOption(id, CupsReceiptPrinter.DisplayName(id))).ToArray();
        ReceiptPrinterPicker.ItemsSource = options;
        ReceiptPrinterPicker.SelectedItem = options.FirstOrDefault(option => option.Id == saved);
    }

    private void ReceiptPrinterSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_loadingReceiptPrinters || ReceiptPrinterPicker.SelectedItem is not ReceiptPrinterOption { Id: var printer }
            || printer == _receiptPrintPreferences.PrinterName)
            return;

        UsbReceiptProfile? profile = null;
        if (Run(() =>
        {
            profile = FindUsbReceiptProfile(printer);
            _store.SaveReceiptPrinter(printer);
        }))
        {
            _receiptPrintPreferences = _receiptPrintPreferences with { PrinterName = printer };
            LoadUsbReceiptProfile(profile);
            ReceiptPrinterStatus.Text = "";
        }
        else
        {
            ReceiptPrinterPicker.SelectedItem = (ReceiptPrinterPicker.ItemsSource as ReceiptPrinterOption[])?
                .FirstOrDefault(option => option.Id == _receiptPrintPreferences.PrinterName);
        }
        UpdateReceiptPrinterControls();
    }

    private UsbReceiptProfile? FindUsbReceiptProfile(string? printer) => printer is not null && CupsReceiptPrinter.IsUsb(printer)
        ? _store.GetReceiptUsbProfile(printer) : null;

    private void LoadUsbReceiptProfile(UsbReceiptProfile? profile)
    {
        _usbReceiptProfile = profile;
        _sampleReceipt = null;
        if (profile is not null)
        {
            UsbReceiptWidth.Value = profile.WidthDots;
            UsbReceiptCutMode.SelectedIndex = (int)profile.Cut;
        }
    }

    private void SaveUsbReceiptProfile(object? sender, RoutedEventArgs e)
    {
        if (_usbReceiptProfile is null || _receiptPrintPreferences.PrinterName is not { } printer)
            return;

        if (UsbReceiptWidth.Value is not { } width || width != decimal.Truncate(width) || UsbReceiptCutMode.SelectedIndex < 0)
        {
            ReceiptPrinterStatus.Text = "Введіть ширину друку в цілих точках і виберіть режим обрізання.";
            return;
        }

        var profile = new UsbReceiptProfile((int)width, (UsbReceiptCut)UsbReceiptCutMode.SelectedIndex);
        if (Run(() => _store.SaveReceiptUsbProfile(printer, profile)))
        {
            LoadUsbReceiptProfile(profile);
            ReceiptPrinterStatus.Text = "Налаштування USB-принтера збережено.";
        }
    }

    private void SaveUsbQueueEnabled()
    {
        var enabled = UsbReceiptQueueEnabled.IsChecked == true;
        if (enabled == _receiptPrintPreferences.QueueUsb)
            return;

        if (Run(() => _store.SetReceiptUsbQueue(enabled)))
        {
            _receiptPrintPreferences = _receiptPrintPreferences with { QueueUsb = enabled };
            var discarded = (_receiptPrinter as CupsReceiptPrinter)?.SetUsbQueueEnabled(enabled) ?? 0;
            ReceiptPrinterStatus.Text = enabled ? "Чергу USB-друку ввімкнено."
                : discarded > 0 ? $"Чергу USB-друку вимкнено. Видалено чеків з черги — {discarded}." : "Чергу USB-друку вимкнено.";
        }
        else
            UsbReceiptQueueEnabled.IsChecked = _receiptPrintPreferences.QueueUsb;
    }

    private void ShowUsbQueueFailure(UsbReceiptJob job, Exception error) => Dispatcher.UIThread.Post(() =>
    {
        if (!_automaticReceiptQueueClosed)
            ShowError($"{job.Description}. Друк на «{CupsReceiptPrinter.DisplayName(job.Printer)}» не підтверджено. {error.Message}");
    });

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
        SplitReceiptRenderer.Render(SplitReceipt.Sample(_receiptPrintPreferences.IncludeStandings), _usbReceiptProfile);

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
            var profile = _usbReceiptProfile;
            await new ReceiptPreviewDialog(Render(), _receiptPrinter, _receiptPrintPreferences.PrinterName,
                includeStandings ? Render : null, profile).ShowDialog(this);

            ReceiptPrintout Render()
            {
                var readout = _store.GetReadout(competition.Id, selected.Id);
                if (readout is null || readout.ParticipantId != selected.ParticipantId)
                    throw new RegistrationException("Зчитку змінено або видалено. Оновіть вибір у журналі.");
                return RenderReadoutReceipt(_store, StageReport(competition), readout, _courses, includeStandings, profile);
            }
        });
    }

    private ReceiptPrintout RenderReadoutReceipt(EventStore store, Competition competition, CardReadout readout, IReadOnlyList<Course> courses,
        bool includeStandings, UsbReceiptProfile? profile)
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
        return SplitReceiptRenderer.Render(receipt, profile);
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
            var submission = await _receiptPrinter.PrintAsync(printer.Id, GetSampleReceipt(), _usbReceiptProfile);
            ReceiptPrinterStatus.Text = submission switch
            {
                ReceiptSubmission.UsbQueued => $"Тестовий чек додано до USB-черги «{printer.Label}».",
                ReceiptSubmission.UsbSent => $"Тестовий чек надіслано через USB на «{printer.Label}».",
                _ => $"Тестовий чек передано в чергу «{printer.Label}»."
            };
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
        UsbReceiptSettings.IsVisible = _receiptPrinter.IsSupported && _usbReceiptProfile is not null;
        UsbReceiptSettings.IsEnabled = canSelect;
        AutomaticReceiptPrintEnabled.IsEnabled = _receiptPrinter.IsSupported && _receiptPrintPreferences.PrinterName is not null;
    }
}
