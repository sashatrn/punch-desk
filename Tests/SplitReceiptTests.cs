using Avalonia.Controls;
using Avalonia.Controls.Primitives;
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

    [Fact]
    public void ReceiptStandingsUseTheLiveGroupOrderAndIdentifyParticipantsById()
    {
        var store = new EventStore(Path.Combine(_directory.FullName, "standings.db"));
        var eventId = store.AddCompetition("Тест", new DateOnly(2027, 4, 17));
        store.AddCourse(eventId, "Середня", "31");
        var courseId = Assert.Single(store.GetCourses(eventId)).Id;
        store.AddClass(eventId, "Ж21", courseId);
        store.AddClass(eventId, "Ж35", courseId);
        store.AddParticipants(eventId,
        [
            Participant("Коваль", "Ірина", 101), Participant("Коваль", "Ірина", 102), Participant("Бондар", "Ірина", 103),
            Participant("Марчук", "Олена", 104), Participant("Лисенко", "Надія", 105), Participant("Олійник", "Софія", 201, "Ж35")
        ]);
        var start = new DateTimeOffset(2027, 4, 17, 12, 0, 0, TimeSpan.Zero);
        AddReadout(101, 18);
        AddReadout(102, 10);
        AddReadout(103, 10);
        AddReadout(104, 15);
        AddReadout(105, 8, 45);
        AddReadout(201, 7);

        var participant = Assert.Single(store.GetParticipants(eventId), row => row.Chip == "101");
        var group = store.GetParticipantGroupResults(eventId, participant.Id)!;
        var standings = SplitReceipt.CurrentStandings.From(group, participant.Id, start.AddMinutes(20));
        Assert.Equal("Ж21", standings.Group);
        Assert.Equal("12:20:00", standings.AsOf);
        Assert.Equal(4, standings.Place);
        Assert.Equal([1, 1, 3], standings.Leaders.Select(leader => leader.Place));
        Assert.Equal(["Бондар Ірина", "Коваль Ірина", "Марчук Олена"], standings.Leaders.Select(leader => leader.Name));
        var liveGroup = Assert.Single(store.GetResults(eventId)!.Groups, item => item.Name == standings.Group);
        Assert.Equal(liveGroup.Rows.ToArray(), group.Rows.ToArray());

        static ParticipantRow Participant(string family, string given, int chip, string group = "Ж21") => new()
        { FamilyName = family, GivenName = given, Chip = chip.ToString(), ClassName = group };

        void AddReadout(int chip, int minutes, int code = 31)
        {
            var finish = start.AddMinutes(minutes);
            store.AddReadout(eventId, new CardReadoutInput(chip, finish, start, finish, [new(code, start.AddMinutes(2))]));
        }
    }

    [AvaloniaTheory]
    [InlineData("GEOS_RP_3101", "передано в чергу")]
    [InlineData(EscPosReceiptTests.UsbPrinter, "додано до USB-черги")]
    public async Task SettingsSaveThePrinterAndPreviewTheSameSampleSentForTestPrint(string printerId, string status)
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
            var standings = window.FindControl<CheckBox>("ReceiptStandingsEnabled")!;
            Assert.True(standings.IsChecked);
            standings.IsChecked = false;
            Assert.Equal(new ReceiptPrintPreferences(IncludeStandings: false), new EventStore(path).GetReceiptPrintPreferences());
            Click(window, "PreviewReceiptButton");
            var dialog = Assert.Single(window.OwnedWindows.OfType<ReceiptPreviewDialog>());
            Assert.NotNull(dialog.FindControl<Image>("ReceiptImage")!.Source);
            Assert.Empty(printer.Jobs);
            dialog.Close();
            await FlushUi();

            var printButton = window.FindControl<Button>("PrintTestReceiptButton")!;
            Assert.False(printButton.IsEnabled);
            var picker = window.FindControl<ComboBox>("ReceiptPrinterPicker")!;
            picker.SelectedItem = Assert.Single(picker.Items.OfType<ReceiptPrinterOption>(), option => option.Id == printerId);
            await FlushUi();
            Assert.True(printButton.IsEnabled);
            Assert.Equal(new ReceiptPrintPreferences(printerId, IncludeStandings: false), new EventStore(path).GetReceiptPrintPreferences());
            Click(window, "PrintTestReceiptButton");
            var job = Assert.Single(printer.Jobs);
            Assert.Equal(printerId, job.Printer);
            Assert.Equal(80, job.Receipt.WidthMm);
            Assert.Equal(CupsReceiptPrinter.IsUsb(printerId) ? UsbReceiptProfile.Geos : null, job.Profile);
            Assert.Equal(SplitReceiptRenderer.Render(SplitReceipt.Sample()).PreviewPng, job.Receipt.PreviewPng);
            Assert.Contains(status, window.FindControl<TextBlock>("ReceiptPrinterStatus")!.Text);
            standings.IsChecked = true;
            Click(window, "PrintTestReceiptButton");
            var withStandings = printer.Jobs[1].Receipt;
            Assert.Equal(SplitReceiptRenderer.Render(SplitReceipt.Sample(includeStandings: true)).PreviewPng, withStandings.PreviewPng);
            Assert.True(withStandings.HeightMm > job.Receipt.HeightMm);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task UsbSettingsRememberEachPrinterAndKeepTheSavedPrinterSelectableWhileOffline()
    {
        var path = Path.Combine(_directory.FullName, "usb-print.db");
        var store = new EventStore(path);
        store.SaveReceiptPrinter(EscPosReceiptTests.UsbPrinter);
        var printer = new TestPrinter { Printers = ["EPSON", EscPosReceiptTests.OtherUsbPrinter] };
        var window = new MainWindow(store, _ => throw new InvalidOperationException(), () => [], receiptPrinter: printer);
        window.Show();
        try
        {
            Click(window, "SettingsNav");
            await FlushUi();
            var picker = window.FindControl<ComboBox>("ReceiptPrinterPicker")!;
            Assert.Equal(EscPosReceiptTests.UsbPrinter, Assert.IsType<ReceiptPrinterOption>(picker.SelectedItem).Id);
            Assert.Contains("зараз недоступний", window.FindControl<TextBlock>("ReceiptPrinterStatus")!.Text);
            var width = window.FindControl<NumericUpDown>("UsbReceiptWidth")!;
            var cut = window.FindControl<ComboBox>("UsbReceiptCutMode")!;
            var queue = window.FindControl<CheckBox>("UsbReceiptQueueEnabled")!;
            Assert.Equal(576, width.Value);
            Assert.Equal((int)UsbReceiptCut.Partial, cut.SelectedIndex);
            Assert.True(queue.IsChecked);

            Select(EscPosReceiptTests.OtherUsbPrinter);
            Assert.Equal(384, width.Value);
            Assert.Equal((int)UsbReceiptCut.None, cut.SelectedIndex);
            width.Value = 420;
            cut.SelectedIndex = (int)UsbReceiptCut.Full;
            Click(window, "SaveUsbReceiptProfileButton");
            var profile = new UsbReceiptProfile(420, UsbReceiptCut.Full);
            Assert.Equal(profile, new EventStore(path).GetReceiptUsbProfile(EscPosReceiptTests.OtherUsbPrinter));
            Click(window, "PrintTestReceiptButton");
            var job = Assert.Single(printer.Jobs);
            Assert.Equal(profile, job.Profile);
            Assert.Equal(SplitReceiptRenderer.Render(SplitReceipt.Sample(true), profile).PreviewPng, job.Receipt.PreviewPng);

            queue.IsChecked = false;
            Assert.False(new EventStore(path).GetReceiptPrintPreferences().QueueUsb);
            Select(EscPosReceiptTests.UsbPrinter);
            Assert.Equal(576, width.Value);
            Assert.Equal((int)UsbReceiptCut.Partial, cut.SelectedIndex);
            Select(EscPosReceiptTests.OtherUsbPrinter);
            Assert.Equal(420, width.Value);
            Assert.Equal((int)UsbReceiptCut.Full, cut.SelectedIndex);
            Assert.False(queue.IsChecked);

            Select("EPSON");
            Assert.False(width.IsEffectivelyVisible);

            void Select(string id) => picker.SelectedItem = Assert.Single(picker.Items.OfType<ReceiptPrinterOption>(), option => option.Id == id);
        }
        finally
        {
            window.Close();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExistingPrinterSettingsMigrateWithStandingsOnAndKeepChoicesOnPrinterChange(bool hasAutoPrint)
    {
        var path = Path.Combine(_directory.FullName, "print.db");
        var store = new EventStore(path);
        using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                DROP TABLE print_preferences;
                CREATE TABLE print_preferences (id INTEGER PRIMARY KEY, printer_name TEXT NOT NULL);
                INSERT INTO print_preferences VALUES (1, 'GEOS_RP_3101');
                """;
            command.ExecuteNonQuery();
            if (hasAutoPrint)
            {
                command.CommandText = "ALTER TABLE print_preferences ADD COLUMN auto_print INTEGER NOT NULL DEFAULT 1";
                command.ExecuteNonQuery();
            }
        }

        store = new EventStore(path);
        Assert.Equal(new ReceiptPrintPreferences("GEOS_RP_3101", AutoPrint: hasAutoPrint), store.GetReceiptPrintPreferences());
        store.SetReceiptAutoPrint(true);
        store.SetReceiptStandings(false);
        store.SaveReceiptPrinter("OtherPrinter");
        Assert.Equal(new ReceiptPrintPreferences("OtherPrinter", AutoPrint: true, IncludeStandings: false),
            new EventStore(path).GetReceiptPrintPreferences());
    }

    [AvaloniaTheory]
    [InlineData(true, "GEOS_RP_3101", "передано в чергу")]
    [InlineData(false, EscPosReceiptTests.OtherUsbPrinter, "додано до USB-черги")]
    public async Task ManualPrintingUsesTheSelectedOlderReadout(bool fromParticipants, string printerId, string status)
    {
        var store = new EventStore(Path.Combine(_directory.FullName, "print.db"));
        store.SaveReceiptPrinter(printerId);
        var profile = CupsReceiptPrinter.IsUsb(printerId) ? new UsbReceiptProfile(384, UsbReceiptCut.None) : null;
        if (profile is not null)
            store.SaveReceiptUsbProfile(printerId, profile);
        var competition = CreateCompetitionWithReadouts(store, out var older);
        var course = Assert.Single(store.GetCourses(competition.Id));
        var receipt = SplitReceipt.From(competition, older, course, store.GetReadoutPunches(competition.Id, older.Id),
            store.GetControlPoints(competition.Id));
        Assert.Equal("7:12", Assert.Single(receipt.Rows, row => row.Control == "42").Pace);
        var clock = new ReceiptTestClock(new DateTimeOffset(2027, 4, 17, 12, 35, 0, TimeSpan.Zero));
        var printer = new TestPrinter { FailNextJob = true };
        var window = new MainWindow(store, _ => throw new InvalidOperationException(), () => [], receiptPrinter: printer, receiptClock: clock);
        window.Show();
        try
        {
            if (fromParticipants)
            {
                Click(window, "ParticipantsNav");
                await FlushUi();
                window.FindControl<DataGrid>("ParticipantsGrid")!.SelectedIndex = 0;
                window.FindControl<ToggleButton>("ParticipantReadoutToggle")!.IsChecked = true;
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
            var beforePrint = dialog.FindControl<Image>("ReceiptImage")!.Source;
            var participantId = older.ParticipantId!.Value;
            Assert.Null(Assert.Single(store.GetParticipantGroupResults(competition.Id, participantId)!.Rows).Place);
            store.AddReadout(competition.Id, new CardReadoutInput(older.Chip, older.ReceivedAt.AddHours(1), older.Start,
                older.Start!.Value.AddMinutes(20), store.GetReadoutPunches(competition.Id, older.Id)));
            clock.Now = clock.Now.AddMinutes(2);

            Click(dialog, "PrintReceiptButton");
            var job = Assert.Single(printer.Jobs);
            Assert.Equal(printerId, job.Printer);
            Assert.Equal(profile, job.Profile);
            var expected = SplitReceiptRenderer.Render(receipt with
            {
                Standings = new SplitReceipt.CurrentStandings("Ж21", "12:37:00", 1, [new(1, "Коваль Ірина", "20:00")])
            }, profile);
            Assert.Equal(expected.PreviewPng, job.Receipt.PreviewPng);
            Assert.NotSame(beforePrint, dialog.FindControl<Image>("ReceiptImage")!.Source);
            Assert.Contains(status, dialog.FindControl<TextBlock>("PrinterStatus")!.Text);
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
        public List<(string Printer, ReceiptPrintout Receipt, UsbReceiptProfile? Profile)> Jobs { get; } = [];
        public string[] Printers { get; init; } = ["EPSON", "GEOS_RP_3101", EscPosReceiptTests.UsbPrinter];
        public Task<string[]> GetPrinterNamesAsync() => Task.FromResult(Printers);
        public Task<ReceiptSubmission> PrintAsync(string printer, ReceiptPrintout receipt, UsbReceiptProfile? profile = null)
        {
            if (FailNextJob)
            {
                FailNextJob = false;
                return Task.FromException<ReceiptSubmission>(new IOException("Принтер недоступний."));
            }
            Jobs.Add((printer, receipt, profile));
            return Task.FromResult(CupsReceiptPrinter.IsUsb(printer) ? ReceiptSubmission.UsbQueued : ReceiptSubmission.SystemQueue);
        }
    }
}

internal sealed class ReceiptTestClock(DateTimeOffset now) : TimeProvider
{
    internal DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
}
