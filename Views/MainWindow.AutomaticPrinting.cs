using System.Threading.Channels;
using Avalonia.Threading;
using PunchDesk.Data;
using PunchDesk.Reports;

namespace PunchDesk.Views;

public partial class MainWindow
{
    private readonly Channel<AutomaticReceipt> _automaticReceiptQueue = Channel.CreateUnbounded<AutomaticReceipt>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private bool _automaticReceiptQueueClosed;

    private void InitializeAutomaticReceiptQueue()
    {
        if (!_receiptPrinter.IsSupported)
            return;

        _ = Task.Run(PrintAutomaticReceipts);
        Closed += (_, _) =>
        {
            _automaticReceiptQueueClosed = true;
            _automaticReceiptQueue.Writer.TryComplete();
        };
    }

    private void QueueAutomaticReceipt(EventStore store, Competition competition, long readoutId, long participantId, int chip)
    {
        if (_receiptPrinter.IsSupported && _receiptPrintPreferences is
            { AutoPrint: true, PrinterName: { } printer, IncludeStandings: var includeStandings })
            _automaticReceiptQueue.Writer.TryWrite(new AutomaticReceipt(store, competition, readoutId, participantId, chip, printer, includeStandings,
                _usbReceiptProfile));
    }

    private async Task PrintAutomaticReceipts()
    {
        await foreach (var job in _automaticReceiptQueue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                var readout = job.Store.GetReadout(job.Competition.Id, job.ReadoutId);
                if (readout is null || readout.ParticipantId != job.ParticipantId || readout.SimulationRunId.HasValue)
                    continue;

                var receipt = RenderReadoutReceipt(job.Store, job.Competition, readout, job.Store.GetCourses(job.Competition.Id),
                    job.IncludeStandings, job.Profile);
                if (job.Store.IsCompetitionActive(job.Competition.Id))
                    await _receiptPrinter.PrintAsync(job.Printer, receipt, job.Profile).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_automaticReceiptQueueClosed)
                        ShowError($"Зчитку чипа {job.Chip} збережено. Не вдалося надрукувати спліти. {error.Message}");
                });
            }
        }
    }

    private sealed record AutomaticReceipt(EventStore Store, Competition Competition, long ReadoutId, long ParticipantId, int Chip, string Printer,
        bool IncludeStandings, UsbReceiptProfile? Profile);
}
