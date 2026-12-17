using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PdfSharp.Pdf.IO;
using PunchDesk.Data;
using PunchDesk.Reports;
using PunchDesk.Views;
using SkiaSharp;
using Xunit;

namespace PunchDesk.Tests;

public sealed class SplitReceiptTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("punchdesk-print-");

    [Fact]
    public void SplitsUseCourseComparisonAndDoNotInventALegAcrossAMissingControl()
    {
        var sample = SplitReceipt.Sample();
        Assert.Equal("Помилки на дистанції", sample.Status);
        Assert.Equal("23:34", sample.Elapsed);
        Assert.Equal(new SplitReceipt.Row("33", "01:14", "01:14", null), sample.Rows[0]);
        Assert.Equal("Зайва відмітка", Assert.Single(sample.Rows, row => row.Control == "47").Issue);
        Assert.Equal(new SplitReceipt.Row("46", null, null, "Пропущено"), Assert.Single(sample.Rows, row => row.Control == "46"));
        Assert.Null(Assert.Single(sample.Rows, row => row.Control == "41").Split);
        Assert.Equal(new SplitReceipt.Row("Фініш", "23:34", "03:24", null), sample.Rows[^1]);
    }

    [Fact]
    public void PreviewAndPdfUseTheSame80MmRollAndGrowWithTheCourse()
    {
        var sample = SplitReceipt.Sample();
        var shortReceipt = SplitReceiptRenderer.Render(sample);
        var tallReceipt = SplitReceiptRenderer.Render(sample with
        {
            Competition = new string('Ж', 100),
            Rows = Enumerable.Repeat(sample.Rows, 20).SelectMany(rows => rows).ToArray()
        });
        Assert.Equal(80, shortReceipt.WidthMm);
        Assert.Equal(shortReceipt.WidthMm, tallReceipt.WidthMm);
        Assert.True(tallReceipt.HeightMm > shortReceipt.HeightMm * 4);
        foreach (var receipt in new[] { shortReceipt, tallReceipt })
        {
            using var pdf = PdfReader.Open(new MemoryStream(receipt.Pdf), PdfDocumentOpenMode.Import);
            var page = Assert.Single(pdf.Pages.Cast<PdfSharp.Pdf.PdfPage>());
            // Skia stores MediaBox dimensions in whole PDF points.
            Assert.InRange(Math.Abs(receipt.WidthMm - page.Width.Millimeter), 0, 0.18);
            Assert.InRange(Math.Abs(receipt.HeightMm - page.Height.Millimeter), 0, 0.18);
            using var preview = SKBitmap.Decode(receipt.PreviewPng);
            Assert.InRange(preview.Width, 639, 641);
            Assert.InRange(Math.Abs(preview.Height - receipt.HeightMm * 203 / 25.4), 0, 2);
        }
    }

    [AvaloniaFact]
    public async Task SettingsSaveThePrinterAndPreviewTheSameSampleSentForTestPrint()
    {
        var path = Path.Combine(_directory.FullName, "print.db");
        var store = new EventStore(path);
        var printer = new TestPrinter();
        var window = new MainWindow(store, _ => throw new InvalidOperationException(), () => [], receiptPrinter: printer);
        window.Show();
        try
        {
            Click(window, "SettingsNav");
            await FlushUi();
            Click(window, "PreviewReceiptButton");
            var dialog = Assert.Single(window.OwnedWindows.OfType<ReceiptPreviewDialog>());
            Assert.NotNull(dialog.FindControl<Image>("ReceiptImage")!.Source);
            Assert.Empty(printer.Jobs);
            dialog.Close();
            await FlushUi();

            var printButton = window.FindControl<Button>("PrintTestReceiptButton")!;
            Assert.False(printButton.IsEnabled);
            window.FindControl<ComboBox>("ReceiptPrinterPicker")!.SelectedItem = "GEOS_RP_3101";
            await FlushUi();
            Assert.True(printButton.IsEnabled);
            Assert.Equal("GEOS_RP_3101", new EventStore(path).GetReceiptPrinter());
            Click(window, "PrintTestReceiptButton");
            var job = Assert.Single(printer.Jobs);
            Assert.Equal("GEOS_RP_3101", job.Printer);
            Assert.Equal(80, job.Receipt.WidthMm);
            Assert.Contains("передано в чергу", window.FindControl<TextBlock>("ReceiptPrinterStatus")!.Text);
        }
        finally
        {
            window.Close();
        }
    }

    private static void Click(Window window, string name) =>
        window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task FlushUi() => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

    public void Dispose() => _directory.Delete(recursive: true);

    private sealed class TestPrinter : IReceiptPrinter
    {
        public bool IsSupported => true;
        public List<(string Printer, ReceiptPrintout Receipt)> Jobs { get; } = [];
        public Task<string[]> GetPrinterNamesAsync() => Task.FromResult<string[]>(["EPSON", "GEOS_RP_3101"]);
        public Task PrintAsync(string printer, ReceiptPrintout receipt)
        {
            Jobs.Add((printer, receipt));
            return Task.CompletedTask;
        }
    }
}
