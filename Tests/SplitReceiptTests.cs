using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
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
        Assert.Contains(sample.Rows, row => row.ControlLabel == "47\u00a0+");
        Assert.Equal(new SplitReceipt.Row("46", null, null, PunchMatch.Missing), Assert.Single(sample.Rows, row => row.Control == "46"));
        Assert.Contains(sample.Rows, row => row.ControlLabel == "46\u00a0×");
        Assert.Equal("×\u00a0—\u00a0пропущений КП    +\u00a0—\u00a0зайва відмітка", sample.Legend);
        Assert.Null(Assert.Single(sample.Rows, row => row.Control == "41").Split);
        Assert.Equal(new SplitReceipt.Row("Фініш", "23:34", "03:24", null), sample.Rows[^1]);
    }

    [Fact]
    public void OutOfOrderMarkIsExplainedOnceAndCleanReceiptHasNoLegend()
    {
        var competition = new Competition(1, "Старт", new DateOnly(2027, 4, 17));
        var course = new Course(1, "Середня", "31 42 45 46");
        var start = new DateTimeOffset(2027, 4, 17, 12, 0, 0, TimeSpan.Zero);
        var finish = start.AddMinutes(10);
        var readout = new CardReadout(1, 101, finish, start, finish, 1, "Коваль Ірина", "Ж21", course.Id, 4);

        var outOfOrder = SplitReceipt.From(competition, readout, course, Punches([31, 45, 46, 42]));
        Assert.Equal(2, outOfOrder.Rows.Count(row => row.ControlLabel == "42\u00a0!"));
        Assert.Equal("!\u00a0—\u00a0поза порядком", outOfOrder.Legend);

        var clean = SplitReceipt.From(competition, readout, course, Punches([31, 42, 45, 46]));
        Assert.All(clean.Rows, row => Assert.Equal(row.Control, row.ControlLabel));
        Assert.Empty(clean.Legend);

        CardPunch[] Punches(int[] codes) => codes.Select((code, index) => new CardPunch(code, start.AddMinutes(index + 1))).ToArray();
    }

    [Fact]
    public void PaceFollowsActualPunchesIncludingExtraControlsAndSkipsUncertainLegs()
    {
        var competition = new Competition(1, "Старт", new DateOnly(2027, 4, 17));
        var course = new Course(1, "Середня", "31 42 45 50 60 70 80 81 82");
        var start = new DateTimeOffset(2027, 4, 17, 12, 0, 0, TimeSpan.Zero);
        var finish = start.AddMinutes(70);
        CardPunch[] punches =
        [
            new(31, start.AddMinutes(1)), new(33, start.AddMinutes(11)), new(42, start.AddMinutes(16)),
            new(50, start.AddMinutes(26)), new(60, start.AddMinutes(36)), new(70, start.AddMinutes(46)),
            new(80, start.AddMinutes(56)), new(81, start.AddMinutes(55)), new(82, start.AddMinutes(65))
        ];
        ControlPoint[] points =
        [
            Point(31, 0), Point(33, 0.01), Point(42, 0.02), Point(45, 0.025), Point(50, 0.03),
            Point(60, 0.04), Point(60, 0.05), Point(70, 0.05), Point(80, 0.05), Point(81, 0.06),
            new("82", 82, MapPosition: new MapPosition(100, 100))
        ];
        var readout = new CardReadout(1, 101, finish, start, finish, 1, "Коваль Ірина", "Ж21", course.Id, punches.Length);
        var rows = SplitReceipt.From(competition, readout, course, punches, points).Rows.ToDictionary(row => row.Control);

        Assert.Equal("33\u00a0+", rows["33"].ControlLabel);
        Assert.Equal("9:00", rows["33"].Pace);
        Assert.Equal("4:30", rows["42"].Pace);
        Assert.Null(rows["45"].Pace);
        Assert.Equal("9:00", rows["50"].Pace);
        foreach (var control in new[] { "31", "60", "70", "80", "81", "82", "Фініш" })
            Assert.Null(rows[control].Pace);

        static ControlPoint Point(int code, double longitude) =>
            new(CourseControl.FormatCode(code), code, Position: new GeoPosition(0, longitude));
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
            Assert.Equal(new ReceiptPrintPreferences("GEOS_RP_3101"), new EventStore(path).GetReceiptPrintPreferences());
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

    [Fact]
    public void ExistingPrinterSettingsMigrateWithAutoPrintOffAndKeepTheChoiceOnPrinterChange()
    {
        var path = Path.Combine(_directory.FullName, "print.db");
        var store = new EventStore(path);
        store.SaveReceiptPrinter("GEOS_RP_3101");
        using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE print_preferences DROP COLUMN auto_print";
            command.ExecuteNonQuery();
        }

        store = new EventStore(path);
        Assert.Equal(new ReceiptPrintPreferences("GEOS_RP_3101"), store.GetReceiptPrintPreferences());
        store.SetReceiptAutoPrint(true);
        store.SaveReceiptPrinter("OtherPrinter");
        Assert.Equal(new ReceiptPrintPreferences("OtherPrinter", AutoPrint: true), new EventStore(path).GetReceiptPrintPreferences());
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManualPrintingUsesTheSelectedOlderReadout(bool fromParticipants)
    {
        var store = new EventStore(Path.Combine(_directory.FullName, "print.db"));
        store.SaveReceiptPrinter("GEOS_RP_3101");
        var competition = CreateCompetitionWithReadouts(store, out var older);
        var course = Assert.Single(store.GetCourses(competition.Id));
        var receipt = SplitReceipt.From(competition, older, course, store.GetReadoutPunches(competition.Id, older.Id),
            store.GetControlPoints(competition.Id));
        Assert.Equal("7:12", Assert.Single(receipt.Rows, row => row.Control == "42").Pace);
        var expected = SplitReceiptRenderer.Render(receipt);
        var printer = new TestPrinter { FailNextJob = true };
        var window = new MainWindow(store, _ => throw new InvalidOperationException(), () => [], receiptPrinter: printer);
        window.Show();
        try
        {
            if (fromParticipants)
            {
                Click(window, "ParticipantsNav");
                await FlushUi();
                window.FindControl<DataGrid>("ParticipantsGrid")!.SelectedIndex = 0;
                await FlushUi();
                var history = window.FindControl<ComboBox>("ParticipantReadoutHistory")!;
                history.SelectedIndex = 1;
            }
            else
            {
                Click(window, "ReadoutsNav");
                await FlushUi();
                var journal = window.FindControl<DataGrid>("ReadoutsGrid")!;
                journal.SelectedIndex = 1;
            }
            await FlushUi();

            var action = fromParticipants ? "PrintParticipantSplitsButton" : "PrintJournalSplitsButton";
            Assert.True(window.FindControl<Button>(action)!.IsVisible);
            Click(window, action);
            var dialog = Assert.Single(window.OwnedWindows.OfType<ReceiptPreviewDialog>());
            Assert.NotNull(dialog.FindControl<Image>("ReceiptImage")!.Source);
            Assert.Empty(printer.Jobs);

            Click(dialog, "PrintReceiptButton");
            Assert.Empty(printer.Jobs);
            Assert.Contains("Не вдалося надіслати чек", dialog.FindControl<TextBlock>("PrinterStatus")!.Text);
            Assert.True(dialog.FindControl<Button>("PrintReceiptButton")!.IsEnabled);
            Click(dialog, "PrintReceiptButton");
            var job = Assert.Single(printer.Jobs);
            Assert.Equal("GEOS_RP_3101", job.Printer);
            Assert.Equal(expected.PreviewPng, job.Receipt.PreviewPng);
            Assert.Contains("передано в чергу", dialog.FindControl<TextBlock>("PrinterStatus")!.Text);
            dialog.Close();
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ManualPreviewWorksWithoutASavedPrinter()
    {
        var store = new EventStore(Path.Combine(_directory.FullName, "print.db"));
        CreateCompetitionWithReadouts(store, out _);
        var printer = new TestPrinter();
        var window = new MainWindow(store, _ => throw new InvalidOperationException(), () => [], receiptPrinter: printer);
        window.Show();
        try
        {
            Click(window, "ReadoutsNav");
            await FlushUi();
            Click(window, "PrintJournalSplitsButton");
            var dialog = Assert.Single(window.OwnedWindows.OfType<ReceiptPreviewDialog>());
            Assert.NotNull(dialog.FindControl<Image>("ReceiptImage")!.Source);
            Assert.False(dialog.FindControl<Button>("PrintReceiptButton")!.IsEnabled);
            Assert.Contains("Виберіть принтер", dialog.FindControl<TextBlock>("PrinterStatus")!.Text);
            Assert.Empty(printer.Jobs);
            dialog.Close();
        }
        finally
        {
            window.Close();
        }
    }

    private static Competition CreateCompetitionWithReadouts(EventStore store, out CardReadout older)
    {
        var eventId = store.AddCompetition("Перевірка друку сплітів", new DateOnly(2027, 4, 17));
        store.AddCourse(eventId, "Середня", "31 42");
        foreach (var point in store.GetControlPoints(eventId))
            store.UpdateControlPoint(eventId, point with { Position = new GeoPosition(0, point.Code == 31 ? 0 : 0.01) });
        store.AddClass(eventId, "Ж21", Assert.Single(store.GetCourses(eventId)).Id);
        store.AddParticipants(eventId, [new ParticipantRow { FamilyName = "Коваль", GivenName = "Ірина", ClassName = "Ж21", Chip = "8000101" }]);
        var start = new DateTimeOffset(2027, 4, 17, 12, 0, 0, TimeSpan.FromHours(3));
        var first = new CardReadoutInput(8000101, start.AddMinutes(20), start, start.AddMinutes(18),
            [new(31, start.AddMinutes(4)), new(42, start.AddMinutes(12))]);
        var olderId = store.AddReadout(eventId, first);
        store.AddReadout(eventId, first with
        {
            ReceivedAt = start.AddMinutes(30), Finish = start.AddMinutes(28), Punches = [new(31, start.AddMinutes(5))]
        });
        older = store.GetReadout(eventId, olderId)!;
        return Assert.Single(store.GetCompetitions());
    }

    private static void Click(Window window, string name) =>
        window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task FlushUi() => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

    public void Dispose() => _directory.Delete(recursive: true);

    private sealed class TestPrinter : IReceiptPrinter
    {
        public bool IsSupported => true;
        public bool FailNextJob { get; set; }
        public List<(string Printer, ReceiptPrintout Receipt)> Jobs { get; } = [];
        public Task<string[]> GetPrinterNamesAsync() => Task.FromResult<string[]>(["EPSON", "GEOS_RP_3101"]);
        public Task PrintAsync(string printer, ReceiptPrintout receipt)
        {
            if (FailNextJob)
            {
                FailNextJob = false;
                return Task.FromException(new IOException("Принтер недоступний."));
            }
            Jobs.Add((printer, receipt));
            return Task.CompletedTask;
        }
    }
}
