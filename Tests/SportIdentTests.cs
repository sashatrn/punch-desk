using System.Collections.Concurrent;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PunchDesk.Data;
using PunchDesk.Reports;
using PunchDesk.SportIdent;
using PunchDesk.Views;
using Xunit;

namespace PunchDesk.Tests;

public sealed class SportIdentTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("punchdesk-si-");

    [Fact]
    public void DecodesRecordedSiacTimingAndKeepsRepeatedControlsAcrossBlocks()
    {
        // The original header bytes are from sportident-rs e80e8a4 (Apache-2.0).
        var header = new byte[128];
        Convert.FromHexString("EEEEEEEEEEEEEEEE1B015A3C8B345A368BD95A3A00C400C40F81C291").CopyTo(header, 0);
        var now = new DateTimeOffset(2026, 12, 18, 19, 0, 0, TimeSpan.Zero);
        var format = SiCardReadout.GetFormat(8503953)!;
        var sprint = SiCardReadout.Decode(8503953, format, header, [], now, TimeZoneInfo.Utc);
        Assert.Equal(now.Date.AddHours(18).AddMinutes(24).AddSeconds(54).AddTicks(2_031_250), sprint.Start?.UtcDateTime);
        Assert.Equal(now.Date.AddHours(18).AddMinutes(24).AddSeconds(58).AddTicks(8_476_562), sprint.Finish?.UtcDateTime);

        header[22] = 33;
        var controls = Enumerable.Range(0, 33).SelectMany(index =>
            new byte[] { 0x0b, index == 17 ? (byte)42 : (byte)31, 0x5a, (byte)(0x36 + index) }).ToArray();
        var result = SiCardReadout.Decode(8503953, format, header, controls, now, TimeZoneInfo.Utc);
        Assert.Equal(33, result.Punches.Count);
        Assert.Equal(42, result.Punches[17].Code);
        Assert.Equal(32, result.Punches.Count(punch => punch.Code == 31));
        Assert.Throws<SiProtocolException>(() => SiCardReadout.Decode(8503953, format, header, controls[..^4], now, TimeZoneInfo.Utc));
    }

    [Fact]
    public void ResolvesStartAndFinishAcrossMidnight()
    {
        var header = FakeStation.Header();
        header[22] = 0;
        new byte[] { 0x0b, 1, 0xa8, 0x9a }.CopyTo(header, 12); // Friday 23:59:22
        new byte[] { 0x0c, 1, 0x00, 0x16 }.CopyTo(header, 16); // Saturday 00:00:22
        var result = SiCardReadout.Decode(8503953, SiCardReadout.GetFormat(8503953)!, header, [],
            new DateTimeOffset(2026, 12, 19, 0, 2, 0, TimeSpan.Zero), TimeZoneInfo.Utc);
        Assert.Equal(TimeSpan.FromMinutes(1), result.Finish - result.Start);
    }

    [Theory]
    [InlineData(8503953, 15, 33, new byte[] { 0, 4, 5 }, 32)]
    [InlineData(9200001, 15, 128, new byte[] { 0, 4, 5, 6, 7 }, 32)]
    [InlineData(7000001, 15, 128, new byte[] { 0, 4, 5, 6, 7 }, 32)]
    [InlineData(1000001, 1, 18, new byte[] { 0 }, 18)]
    [InlineData(1000001, 1, 31, new byte[] { 0, 1 }, 18)]
    [InlineData(1000001, 1, 50, new byte[] { 0, 1 }, 18)]
    [InlineData(2004000, 2, 30, new byte[] { 0, 1 }, 30)]
    [InlineData(2000000, 2, 0, new byte[] { 0 }, 0)]
    public async Task ReadsOnlyTheBlocksNeededForEachCard(int chip, byte series, int punchCount, byte[] blockOrder, int firstBlockPunches)
    {
        using var station = new FakeStation(punchCount, series);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(5));
        var readout = new TaskCompletionSource<CardReadoutInput>(TaskCreationOptions.RunContinuationsAsynchronously);
        station.Insert(chip);
        var reader = new SiReader(station);
        var task = Task.Run(() => reader.RunAsync(_ => Task.CompletedTask,
            _ => Task.FromResult<SiScanRequest?>(new(true, card =>
            {
                readout.SetResult(card!);
                return Task.CompletedTask;
            })), error =>
            {
                readout.TrySetException(new InvalidOperationException(error));
                return Task.CompletedTask;
            }, stop.Token), stop.Token);

        try
        {
            var result = await readout.Task.WaitAsync(stop.Token);
            Assert.Equal(chip, result.Chip);
            Assert.NotNull(result.Start);
            Assert.NotNull(result.Finish);
            var expectedControls = Enumerable.Range(0, punchCount)
                .Select(index => index == 1 ? 42 : index < firstBlockPunches ? 31 : 56);
            Assert.Equal(expectedControls, result.Punches.Select(punch => punch.Code));
            Assert.Equal(blockOrder, station.Commands
                .Where(command => command is [0xff, 2, 0xef, ..]).Select(command => command[4]));
        }
        finally
        {
            stop.Cancel();
            try
            {
                await task;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
        }
    }

    [Theory]
    [InlineData(2000000, 2)]
    [InlineData(2002999, 2)]
    [InlineData(2003000, null)]
    [InlineData(2003999, null)]
    [InlineData(2004000, 2)]
    [InlineData(2999999, 2)]
    [InlineData(3000000, null)]
    [InlineData(6999999, null)]
    [InlineData(7000000, 15)]
    [InlineData(7999999, 15)]
    [InlineData(8000000, 15)]
    public void RecognizesCard8AndCard10NumberRanges(int chip, int? series) =>
        Assert.Equal(series, (int?)SiCardReadout.GetFormat(chip)?.Series);

    [Theory]
    [InlineData(2000000, 2, 31)]
    [InlineData(2000000, 1, 3)]
    [InlineData(7000000, 15, 129)]
    [InlineData(1000001, 1, 51)]
    [InlineData(9200001, 15, 129)]
    [InlineData(1000001, 15, 3)]
    public void RejectsInconsistentCardHeaders(int chip, byte series, byte punchCount)
    {
        var header = FakeStation.Header(chip);
        header[22] = punchCount;
        header[24] = series;
        Assert.Throws<SiProtocolException>(() => SiCardReadout.PunchCount(header, chip, SiCardReadout.GetFormat(chip)!));
    }

    [Fact]
    public async Task PerformsHandshakeRejectsACorruptCardBlockAndAcceptsAReinsertedCard()
    {
        using var station = new FakeStation();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(5));
        var readouts = new List<CardReadoutInput>();
        var errors = new List<string>();
        station.CorruptNextBlock = true;
        station.Insert(8503953);
        var firmware = "";
        var reader = new SiReader(station);
        var task = Task.Run(() => reader.RunAsync(value => { firmware = value; return Task.CompletedTask; },
            _ => Task.FromResult<SiScanRequest?>(new(true, card =>
            {
                Assert.Single(station.Commands, command => command is [0x06]);
                readouts.Add(card!);
                return Task.CompletedTask;
            })), error =>
            {
                errors.Add(error);
                station.Remove();
                station.Insert(8503953);
                station.Insert(8503953);
                return Task.CompletedTask;
            }, stop.Token), stop.Token);

        await WaitFor(() => station.Commands.Count(command => command is [0x06]) == 1, stop.Token);
        await WaitFor(() => station.IncomingCount == 0, stop.Token);
        stop.Cancel();
        try
        {
            await task;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        Assert.Equal("прошивка 6.56", firmware);
        Assert.Contains("Пошкоджений пакет", Assert.Single(errors));
        Assert.Equal(8503953, Assert.Single(readouts).Chip);
        Assert.Equal([31, 42, 31], readouts[0].Punches.Select(punch => punch.Code));
        Assert.Equal("FF02F0014D6D0A03", Convert.ToHexString(station.Commands.First()));
        Assert.Single(station.Commands, command => command is [0x06]);
        Assert.Equal(3, station.Commands.Count(command => command is [0xff, 2, 0xef, ..]));
    }

    [AvaloniaFact]
    public async Task ReaderRoutesTableAssignmentRaceReadoutAndOneShotInBothDialogs()
    {
        var store = new EventStore(Path.Combine(_directory.FullName, "test.db"));
        var race = store.AddCompetition("Тест BSM7", new DateOnly(2026, 12, 18));
        store.AddCourse(race, "Середня", "31 42 31");
        store.AddClass(race, "Ж21", Assert.Single(store.GetCourses(race)).Id);
        store.AddParticipants(race,
            [new ParticipantRow { FamilyName = "Коваль", GivenName = "Олена", ClassName = "Ж21", IsChipRented = false }]);
        using var station = new FakeStation();
        var prompts = new List<int>();
        var window = new MainWindow(store, _ => station, () => ["BSM7 test"], volume =>
        {
            prompts.Add(volume);
            return Task.FromResult(true);
        });
        window.Show();
        var token = TestContext.Current.CancellationToken;
        try
        {
            Click(window, "SettingsNav");
            window.FindControl<ComboBox>("ReaderPort")!.SelectedIndex = 0;
            window.FindControl<Slider>("RentalPromptVolume")!.Value = 35;
            Click(window, "ReaderConnectionButton");
            await WaitFor(() => window.FindControl<TextBlock>("ReaderConnection")!.Text!.Contains("підключена ·"), token);

            Click(window, "ParticipantsNav");
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            window.FindControl<ComboBox>("ReaderMode")!.SelectedIndex = 1;
            var participants = window.FindControl<DataGrid>("ParticipantsGrid")!;
            participants.SelectedIndex = 0;
            await WaitFor(() => window.FindControl<TextBlock>("ReaderDestination")!.Text!.Contains("Коваль Олена"), token);
            station.Insert(8503953);
            await WaitFor(() => store.GetParticipants(race)[0].Chip == "8503953", token);
            Assert.Empty(store.GetReadouts(race));

            station.Remove();
            station.Insert(8503954);
            await WaitFor(() => window.FindControl<Button>("ConfirmChipReplacement")!.IsVisible, token);
            Assert.Equal("8503953", store.GetParticipants(race)[0].Chip);
            Click(window, "ConfirmChipReplacement");
            Assert.Equal("8503954", store.GetParticipants(race)[0].Chip);

            window.FindControl<ComboBox>("ReaderMode")!.SelectedIndex = 0;
            station.Remove();
            station.Insert(8503954);
            await WaitFor(() => store.GetReadouts(race).Count == 1, token);
            Assert.Equal([31, 42, 31], store.GetReadoutPunches(race, store.GetReadouts(race)[0].Id).Select(punch => punch.Code));
            Assert.Empty(prompts);

            Click(window, "AddParticipantButton");
            var add = Assert.Single(window.OwnedWindows.OfType<ParticipantDialog>());
            Assert.True(add.FindControl<CheckBox>("RentedChipInput")!.IsChecked);
            Click(add, "ScanChipButton");
            station.Remove();
            station.Insert(8503955);
            await WaitFor(() => add.FindControl<TextBox>("ChipInput")!.Text == "8503955", token);
            Assert.Single(store.GetReadouts(race));
            Assert.Single(store.GetParticipants(race));
            add.Close(false);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

            participants.SelectedIndex = 0;
            Click(window, "EditParticipantButton");
            var edit = Assert.Single(window.OwnedWindows.OfType<ParticipantDialog>());
            Assert.Equal("8503954", edit.FindControl<TextBox>("ChipInput")!.Text);
            var rental = edit.FindControl<CheckBox>("RentedChipInput")!;
            Assert.False(rental.IsChecked);
            rental.IsChecked = true;
            Click(edit, "ScanChipButton");
            station.Remove();
            station.Insert(8503956);
            await WaitFor(() => edit.FindControl<TextBox>("ChipInput")!.Text == "8503956", token);
            Click(edit, "SaveParticipantButton");
            await WaitFor(() => !edit.IsVisible && store.GetParticipants(race)[0].Chip == "8503956", token);
            Assert.Single(store.GetReadouts(race));
            Assert.Equal("Коваль", store.GetParticipants(race)[0].FamilyName);
            Assert.True(store.GetParticipants(race)[0].IsChipRented);
            Assert.Empty(prompts);

            station.Remove();
            station.Insert(8503956);
            await WaitFor(() => store.GetReadouts(race).Count == 2, token);
            Assert.Equal([35], prompts);
            Click(window, "ReadoutsNav");
            var details = window.FindControl<ReadoutDetails>("JournalReadoutDetails")!;
            var badge = details.FindControl<Border>("RentedChipBadge")!;
            await WaitFor(() => badge.IsVisible, token);
            var journal = window.FindControl<DataGrid>("ReadoutsGrid")!;
            journal.SelectedIndex = 1;
            await WaitFor(() => !badge.IsVisible, token);
            Click(window, "SettingsNav");
            window.FindControl<CheckBox>("RentalPromptEnabled")!.IsChecked = false;
            Click(window, "ReadoutsNav");
            station.Remove();
            station.Insert(8503956);
            await WaitFor(() => store.GetReadouts(race).Count == 3, token);
            Assert.Equal([35], prompts);
            Assert.True(store.GetReadouts(race)[0].IsChipRented);
            Click(window, "SettingsNav");
            Click(window, "ReaderConnectionButton");
            await WaitFor(() => window.FindControl<TextBlock>("ReaderConnection")!.Text == "BSM7-USB від’єднана", token);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneShotChipTransferIsConfirmedWithParticipantSave(bool edit)
    {
        const int chip = 8503953;
        var store = new EventStore(Path.Combine(_directory.FullName, "test.db"));
        var race = store.AddCompetition("Тест передачі чипа", new DateOnly(2026, 12, 18));
        store.AddCourse(race, "Середня", "31 42 31");
        store.AddClass(race, "Ж21", Assert.Single(store.GetCourses(race)).Id);
        store.AddParticipants(race,
            [new ParticipantRow { FamilyName = "Коваль", GivenName = "Олена", ClassName = "Ж21", Chip = "8503953" }]);
        var ownerId = Assert.Single(store.GetParticipants(race)).Id;
        if (edit)
            store.AddParticipants(race,
                [new ParticipantRow { FamilyName = "Савчук", GivenName = "Ірина", ClassName = "Ж21", Chip = "8503954" }]);
        var originalChips = store.GetParticipants(race).Select(row => row.Chip).ToArray();
        using var station = new FakeStation();
        var window = new MainWindow(store, _ => station, () => ["BSM7 test"], _ => Task.FromResult(true));
        var token = TestContext.Current.CancellationToken;
        window.Show();
        try
        {
            Click(window, "SettingsNav");
            window.FindControl<ComboBox>("ReaderPort")!.SelectedIndex = 0;
            Click(window, "ReaderConnectionButton");
            await WaitFor(() => window.FindControl<TextBlock>("ReaderConnection")!.Text!.Contains("підключена ·"), token);
            Click(window, "ParticipantsNav");
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            if (edit)
                window.FindControl<DataGrid>("ParticipantsGrid")!.SelectedIndex = 1;
            Click(window, edit ? "EditParticipantButton" : "AddParticipantButton");

            var dialog = Assert.Single(window.OwnedWindows.OfType<ParticipantDialog>());
            var chipInput = dialog.FindControl<TextBox>("ChipInput")!;
            var save = dialog.FindControl<Button>("SaveParticipantButton")!;
            var status = dialog.FindControl<TextBlock>("ChipCaptureStatus")!;
            var error = dialog.FindControl<TextBlock>("Error")!;
            var confirmLabel = edit ? "Передати чип і зберегти" : "Передати чип і додати";
            Scan();
            await WaitFor(() => error.Text?.Contains("Спочатку збережіть зчитку") == true, token);
            Assert.Single(station.Commands, command => command is [0x06]);
            Assert.Equal(edit ? "8503954" : "", chipInput.Text ?? "");

            var finish = DateTimeOffset.Now;
            var start = finish.AddMinutes(-5);
            var readout = store.AddReadout(race, new CardReadoutInput(chip, finish, start, finish,
                [new(31, start.AddMinutes(1)), new(42, start.AddMinutes(2)), new(31, start.AddMinutes(3))]));
            Scan();
            await WaitFor(() => Equals(save.Content, confirmLabel), token);
            Assert.Equal("8503953", chipInput.Text);
            Assert.Contains("Коваль Олена", status.Text);
            Assert.Equal(originalChips, store.GetParticipants(race).Select(row => row.Chip));
            Assert.Equal(2, station.Commands.Count(command => command is [0x06]));

            chipInput.Text = "8503954";
            chipInput.Text = "8503953";
            Assert.Equal(edit ? "Зберегти" : "Додати", save.Content);
            Scan();
            await WaitFor(() => Equals(save.Content, confirmLabel), token);

            dialog.FindControl<TextBox>("FamilyInput")!.Text = "Савчук";
            dialog.FindControl<TextBox>("GivenInput")!.Text = "";
            Click(dialog, "SaveParticipantButton");
            Assert.True(dialog.IsVisible);
            Assert.Contains("Вкажіть ім’я", error.Text);
            Assert.Equal(originalChips, store.GetParticipants(race).Select(row => row.Chip));

            dialog.FindControl<TextBox>("GivenInput")!.Text = "Ірина";
            Click(dialog, "SaveParticipantButton");
            await WaitFor(() => !dialog.IsVisible, token);
            Assert.Equal(["", "8503953"], store.GetParticipants(race).Select(row => row.Chip));
            Assert.Equal(readout, Assert.Single(store.GetReadouts(race, ownerId)).Id);
            Assert.Equal("Коваль Олена", Assert.Single(Assert.Single(store.GetResults(race)!.Groups).Rows).Name);
            Assert.Equal(3, station.Commands.Count(command => command is [0x06]));

            Click(window, "SettingsNav");
            Click(window, "ReaderConnectionButton");
            await WaitFor(() => window.FindControl<TextBlock>("ReaderConnection")!.Text == "BSM7-USB від’єднана", token);

            void Scan()
            {
                Click(dialog, "ScanChipButton");
                station.Remove();
                station.Insert(chip);
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ReaderAcknowledgesRejectedAndCancelledTransfersAndKeepsBothOwnersReadouts()
    {
        const int chip = 8503953;
        var store = new EventStore(Path.Combine(_directory.FullName, "test.db"));
        var race = store.AddCompetition("Повторне використання чипа", new DateOnly(2026, 12, 18));
        store.AddCourse(race, "Середня", "31 42 31");
        store.AddClass(race, "Ж21", Assert.Single(store.GetCourses(race)).Id);
        store.AddParticipants(race,
        [
            new ParticipantRow { FamilyName = "Коваль", GivenName = "Олена", ClassName = "Ж21", Chip = "8503953" },
            new ParticipantRow { FamilyName = "Савчук", GivenName = "Ірина", ClassName = "Ж21" }
        ]);
        var owners = store.GetParticipants(race);
        using var station = new FakeStation();
        var window = new MainWindow(store, _ => station, () => ["BSM7 test"], _ => Task.FromResult(true));
        var token = TestContext.Current.CancellationToken;
        window.Show();
        try
        {
            Click(window, "SettingsNav");
            window.FindControl<ComboBox>("ReaderPort")!.SelectedIndex = 0;
            Click(window, "ReaderConnectionButton");
            await WaitFor(() => window.FindControl<TextBlock>("ReaderConnection")!.Text!.Contains("підключена ·"), token);

            Click(window, "ParticipantsNav");
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var participants = window.FindControl<DataGrid>("ParticipantsGrid")!;
            var mode = window.FindControl<ComboBox>("ReaderMode")!;
            var confirm = window.FindControl<Button>("ConfirmChipReplacement")!;
            var feedback = window.FindControl<TextBlock>("ReaderFeedback")!;
            mode.SelectedIndex = 1;
            participants.SelectedIndex = 1;
            station.Insert(chip);
            await WaitFor(() => feedback.Text?.Contains("Спочатку збережіть зчитку") == true, token);
            Assert.False(confirm.IsVisible);
            Assert.Equal(1, Acknowledgments());
            Assert.Equal(["8503953", ""], store.GetParticipants(race).Select(row => row.Chip));

            mode.SelectedIndex = 0;
            ScanAgain(chip);
            await WaitFor(() => store.GetReadouts(race).Count == 1, token);
            var firstReadout = Assert.Single(store.GetReadouts(race, owners[0].Id));
            Assert.Equal(2, Acknowledgments());

            mode.SelectedIndex = 1;
            ScanAgain(chip);
            await WaitFor(() => confirm.IsVisible, token);
            Assert.Equal("Передати чип", confirm.Content);
            Assert.Contains("від «Коваль Олена» до «Савчук Ірина»", feedback.Text);
            Assert.Equal(3, Acknowledgments());

            var pendingQuestion = feedback.Text;
            ScanAgain(8503954);
            await WaitFor(() => Acknowledgments() == 4, token);
            Assert.Equal(pendingQuestion, feedback.Text);
            Click(window, "CancelChipReplacement");
            Assert.Equal(["8503953", ""], store.GetParticipants(race).Select(row => row.Chip));

            ScanAgain(chip);
            await WaitFor(() => confirm.IsVisible, token);
            Assert.Equal(5, Acknowledgments());
            Click(window, "ConfirmChipReplacement");
            Assert.Equal(["", "8503953"], store.GetParticipants(race).Select(row => row.Chip));
            Assert.Equal(firstReadout.Id, Assert.Single(store.GetReadouts(race, owners[0].Id)).Id);
            Assert.Empty(store.GetReadouts(race, owners[1].Id));

            mode.SelectedIndex = 0;
            ScanAgain(chip);
            await WaitFor(() => store.GetReadouts(race).Count == 2, token);
            Assert.Equal(chip, Assert.Single(store.GetReadouts(race, owners[1].Id)).Chip);
            Assert.Equal(["Коваль Олена", "Савчук Ірина"],
                Assert.Single(store.GetResults(race)!.Groups).Rows.Select(row => row.Name));
            Assert.Equal(6, Acknowledgments());

            Click(window, "SettingsNav");
            Click(window, "ReaderConnectionButton");
            await WaitFor(() => window.FindControl<TextBlock>("ReaderConnection")!.Text == "BSM7-USB від’єднана", token);
        }
        finally
        {
            window.Close();
        }

        int Acknowledgments() => station.Commands.Count(command => command is [0x06]);

        void ScanAgain(int number)
        {
            station.Remove();
            station.Insert(number);
        }
    }

    [AvaloniaTheory]
    [InlineData("GEOS_RP_3101")]
    [InlineData(EscPosReceiptTests.OtherUsbPrinter)]
    public async Task AutomaticReceiptsFollowSavedRegisteredScansWithoutWaitingForThePrinter(string printerId)
    {
        const int firstChip = 8503953;
        const int nextChip = 8503954;
        var path = Path.Combine(_directory.FullName, "test.db");
        var store = new EventStore(path);
        var race = store.AddCompetition("Тест автодруку", new DateOnly(2026, 12, 18));
        store.AddCourse(race, "Середня", "31 42 31");
        var course = Assert.Single(store.GetCourses(race));
        store.AddClass(race, "Ж21", course.Id);
        store.AddParticipants(race,
        [
            new ParticipantRow { FamilyName = "Коваль", GivenName = "Олена", ClassName = "Ж21", Chip = "8503953" },
            new ParticipantRow { FamilyName = "Савчук", GivenName = "Ірина", ClassName = "Ж21", Chip = "8503954" }
        ]);
        var competition = Assert.Single(store.GetCompetitions());
        store.SaveReceiptPrinter(printerId);
        var profile = CupsReceiptPrinter.IsUsb(printerId) ? UsbReceiptProfile.Default : null;
        if (profile is not null)
            store.SaveReceiptUsbProfile(printerId, profile);

        using var station = new FakeStation();
        var printer = new WaitingReceiptPrinter(store, race, printerId);
        var clock = new ReceiptTestClock(new DateTimeOffset(2027, 4, 17, 12, 35, 0, TimeSpan.Zero));
        var window = new MainWindow(store, _ => station, () => ["BSM7 test"], _ => Task.FromResult(true), printer, clock);
        var token = TestContext.Current.CancellationToken;
        window.Show();
        try
        {
            Click(window, "SettingsNav");
            var automatic = window.FindControl<CheckBox>("AutomaticReceiptPrintEnabled")!;
            Assert.False(automatic.IsChecked);
            automatic.IsChecked = true;
            Assert.True(new EventStore(path).GetReceiptPrintPreferences().AutoPrint);

            window.FindControl<MenuItem>("StartOrResumeSimulationMenu")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            window.FindControl<MenuItem>("StopSimulationMenu")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.NotNull(Assert.Single(store.GetReadouts(race)).SimulationRunId);

            Click(window, "SettingsNav");
            window.FindControl<ComboBox>("ReaderPort")!.SelectedIndex = 0;
            Click(window, "ReaderConnectionButton");
            await WaitFor(() => window.FindControl<TextBlock>("ReaderConnection")!.Text!.Contains("підключена ·"), token);

            automatic.IsChecked = false;
            await Scan(firstChip, total: 2);
            automatic.IsChecked = true;
            await Scan(8503955, total: 3);
            Assert.Empty(printer.Jobs);

            await Scan(firstChip, total: 4);
            await WaitFor(() => printer.Jobs.Count == 1, token);
            var first = store.GetReadouts(race)[0];
            var firstJob = Assert.Single(printer.Jobs);
            Assert.Equal(first.Id, firstJob.LastSavedReadoutId);
            Assert.Equal(profile, firstJob.Profile);
            Assert.Equal(ExpectedReceipt(first, includeStandings: true), firstJob.Receipt.PreviewPng);
            Assert.False(firstJob.OnUiThread);

            window.FindControl<CheckBox>("ReceiptStandingsEnabled")!.IsChecked = false;
            await Scan(nextChip, total: 5);
            var second = store.GetReadouts(race)[0];
            Assert.Single(printer.Jobs);
            printer.ReleaseFirstJob.TrySetException(new IOException("Принтер офлайн."));
            await WaitFor(() => printer.Jobs.Count >= 2, token);
            await WaitFor(() => window.FindControl<TextBlock>("Status")!.Text!.Contains("Не вдалося надрукувати спліти"), token);
            var secondJob = printer.Jobs.ToArray()[1];
            Assert.Equal(second.Id, secondJob.LastSavedReadoutId);
            Assert.Equal(ExpectedReceipt(second, includeStandings: false), secondJob.Receipt.PreviewPng);
            Assert.False(secondJob.OnUiThread);
            Assert.Equal(5, store.GetReadouts(race).Count);
            Assert.All(printer.Jobs, job => Assert.Equal(printerId, job.Printer));

            Click(window, "ReaderConnectionButton");
            await WaitFor(() => window.FindControl<TextBlock>("ReaderConnection")!.Text == "BSM7-USB від’єднана", token);
        }
        finally
        {
            printer.ReleaseFirstJob.TrySetResult();
            window.Close();
        }

        async Task Scan(int chip, int total)
        {
            station.Remove();
            station.Insert(chip);
            await WaitFor(() => store.GetReadouts(race).Count == total, token);
        }

        byte[] ExpectedReceipt(CardReadout readout, bool includeStandings)
        {
            var receipt = SplitReceipt.From(competition, readout, course, store.GetReadoutPunches(race, readout.Id));
            if (includeStandings && readout.ParticipantId is { } participantId)
            {
                var group = store.GetParticipantGroupResults(race, participantId)!;
                receipt = receipt with { Standings = SplitReceipt.CurrentStandings.From(group, participantId, clock.GetLocalNow()) };
            }
            return SplitReceiptRenderer.Render(receipt, profile).PreviewPng;
        }
    }

    private sealed class WaitingReceiptPrinter(EventStore store, long race, string printerId) : IReceiptPrinter
    {
        public bool IsSupported => true;
        public TaskCompletionSource ReleaseFirstJob { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<(string Printer, ReceiptPrintout Receipt, UsbReceiptProfile? Profile, bool OnUiThread, long LastSavedReadoutId)> Jobs { get; } = new();
        public Task<string[]> GetPrinterNamesAsync() => Task.FromResult<string[]>([printerId]);

        public async Task<ReceiptSubmission> PrintAsync(string printer, ReceiptPrintout receipt, UsbReceiptProfile? profile = null)
        {
            Jobs.Enqueue((printer, receipt, profile, Dispatcher.UIThread.CheckAccess(), store.GetReadouts(race)[0].Id));
            if (Jobs.Count == 1)
                await ReleaseFirstJob.Task;
            return CupsReceiptPrinter.IsUsb(printer) ? ReceiptSubmission.UsbQueued : ReceiptSubmission.SystemQueue;
        }
    }

    [AvaloniaFact]
    public void SettingsWorkWithoutACompetitionAndRestoreSoundAndPortWhenAvailable()
    {
        var database = Path.Combine(_directory.FullName, "test.db");
        var store = new EventStore(database);
        string[] ports = ["BSM7 test", "other"];
        var previewVolumes = new List<int>();
        var window = new MainWindow(store, _ => throw new InvalidOperationException(), () => ports, volume =>
        {
            previewVolumes.Add(volume);
            return Task.FromResult(false);
        });
        window.Show();
        try
        {
            Click(window, "SettingsNav");
            Assert.True(window.FindControl<ScrollViewer>("SettingsPage")!.IsVisible);
            var port = window.FindControl<ComboBox>("ReaderPort")!;
            var enabled = window.FindControl<CheckBox>("RentalPromptEnabled")!;
            var volume = window.FindControl<Slider>("RentalPromptVolume")!;
            Assert.True(enabled.IsChecked);
            Assert.Equal(100, volume.Value);
            port.SelectedItem = "BSM7 test";
            enabled.IsChecked = false;
            volume.Value = 37;
            Click(window, "TestRentalPromptButton");
            Assert.Equal([37], previewVolumes);
            Assert.Contains("Не вдалося відтворити звук", window.FindControl<TextBlock>("Status")!.Text);
            volume.Value = 0;
            Assert.False(window.FindControl<Button>("TestRentalPromptButton")!.IsEnabled);
            volume.Value = 37;

            ports = ["other"];
            Click(window, "RefreshReaderPorts");
            Assert.Null(port.SelectedItem);
            Assert.True(window.FindControl<TextBlock>("UnavailableReaderPort")!.IsVisible);
            Click(window, "EmptyCompetitionNav");
            Assert.True(window.FindControl<Border>("EmptyEvent")!.IsVisible);
        }
        finally
        {
            window.Close();
        }

        var reopened = new MainWindow(new EventStore(database), _ => throw new InvalidOperationException(), () => ports);
        reopened.Show();
        try
        {
            Click(reopened, "SettingsNav");
            Assert.False(reopened.FindControl<CheckBox>("RentalPromptEnabled")!.IsChecked);
            Assert.Equal(37, reopened.FindControl<Slider>("RentalPromptVolume")!.Value);
            var port = reopened.FindControl<ComboBox>("ReaderPort")!;
            Assert.Null(port.SelectedItem);
            ports = ["other", "BSM7 test"];
            Click(reopened, "RefreshReaderPorts");
            Assert.Equal("BSM7 test", port.SelectedItem);
        }
        finally
        {
            reopened.Close();
        }
    }

    private static void Click(Window window, string name) =>
        window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task WaitFor(Func<bool> predicate, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (!predicate())
            await Task.Delay(20, timeout.Token);
    }

    public void Dispose() => _directory.Delete(recursive: true);

    private sealed class FakeStation(int punchCount = 3, byte series = 15) : ISiTransport
    {
        private readonly BlockingCollection<byte> _incoming = [];
        private int _chip;
        private bool _disposed;

        public bool CorruptNextBlock { get; set; }
        public ConcurrentQueue<byte[]> Commands { get; } = new();
        public int IncomingCount => _incoming.Count;

        public void SetSpeed(int baud) { }

        public void Insert(int chip)
        {
            _chip = chip;
            QueueFrame(0xe8, series, (byte)(chip >> 16), (byte)(chip >> 8), (byte)chip);
        }

        public void Remove() => QueueFrame(0xe7);

        public int ReadByte() => _incoming.TryTake(out var value, 20) ? value : -1;

        public void Write(byte[] bytes)
        {
            Commands.Enqueue(bytes);
            switch (bytes)
            {
                case [0xff, 2, 0xf0, ..]:
                    QueueFrame(0xf0, (byte)'M');
                    break;
                case [0xff, 2, 0x83, ..]:
                    var configuration = new byte[129];
                    "656"u8.CopyTo(configuration.AsSpan(6));
                    configuration[114] = 5;
                    configuration[117] = 5;
                    QueueFrame(0x83, configuration);
                    break;
                case [0xff, 2, 0xef, 1, var block, ..]:
                    var data = new byte[129];
                    data[0] = block;
                    ReadCardBlock(block).CopyTo(data, 1);
                    QueueFrame(0xef, data);
                    break;
            }
        }

        public static byte[] Header(int chip = 8503953)
        {
            var header = new byte[128];
            Convert.FromHexString("2A01A8471B010147").CopyTo(header, 12);
            header[22] = 3;
            header[24] = 15;
            header[25] = (byte)(chip >> 16);
            header[26] = (byte)(chip >> 8);
            header[27] = (byte)chip;
            return header;
        }

        private byte[] ReadCardBlock(byte block)
        {
            if (block == 0)
            {
                var header = Header(_chip);
                header[22] = (byte)punchCount;
                header[24] = series;
                if (series == 1)
                    FillPunches(header.AsSpan(56), firstBlock: true);
                return header;
            }

            var data = new byte[128];
            // The physical BSM7 returned 0xEE in the header fields of block 3.
            Array.Fill(data, (byte)0xee);
            if (block == 1 && series == 2)
            {
                // The first eight bytes are not punches, even if they resemble valid records.
                Convert.FromHexString("0A4DA8500A4EA852").CopyTo(data, 0);
                FillPunches(data.AsSpan(8), firstBlock: true);
            }
            else if (block == 4 && series == 15)
                FillPunches(data, firstBlock: true);
            else if ((block is >= 5 and <= 7 && series == 15) || (block == 1 && series == 1))
                FillPunches(data, firstBlock: false);

            return data;
        }

        private static void FillPunches(Span<byte> data, bool firstBlock)
        {
            ReadOnlySpan<byte> repeated = firstBlock ? [0x0a, 31, 0xa8, 0x55] : [0x0a, 56, 0xa8, 0x57];
            for (var offset = 0; offset < data.Length; offset += 4)
                repeated.CopyTo(data[offset..]);
            if (firstBlock)
                Convert.FromHexString("0A1FA8500A2AA852").CopyTo(data);
        }

        private void QueueFrame(byte command, params byte[] payload)
        {
            byte[] body = [command, (byte)(payload.Length + 2), 0, 1, .. payload];
            var crc = (ushort)((body[0] << 8) | body[1]);
            foreach (var value in body.Skip(2).Concat(body.Length % 2 == 0 ? new byte[2] : new byte[1]))
            {
                for (var mask = 128; mask > 0; mask >>= 1)
                {
                    var carry = (crc & 0x8000) != 0;
                    crc = (ushort)(crc * 2 + ((mask & value) == 0 ? 0 : 1));
                    if (carry) crc ^= 0x8005;
                }
            }

            if (command == 0xef && CorruptNextBlock)
            {
                CorruptNextBlock = false;
                crc ^= 1;
            }

            foreach (var value in new byte[] { 0xff, 2, 2 }.Concat(body).Concat([(byte)(crc >> 8), (byte)crc, (byte)3]))
                _incoming.Add(value);
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _incoming.Dispose();
        }
    }
}
