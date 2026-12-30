using System.Buffers.Binary;
using System.Threading.Channels;
using PunchDesk.Reports;
using SkiaSharp;
using Xunit;

namespace PunchDesk.Tests;

public sealed class EscPosReceiptTests
{
    internal const string UsbPrinter = "usb://Caysn/Thermal%20Printer?serial=GEOS001";
    internal const string OtherUsbPrinter = "usb://Star%20Micronics/TSP100?serial=STAR001";

    [Fact]
    public void PreservesTheRasterAtFullResolutionAndCutsOnceAfterTheLastBand()
    {
        using var bitmap = new SKBitmap(640, 65);
        bitmap.Erase(SKColors.White);
        bitmap.SetPixel(32, 0, SKColors.Black);
        bitmap.SetPixel(607, 64, SKColors.Black);
        using var image = SKImage.FromBitmap(bitmap);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);

        var result = EscPosReceipt.Encode(new ReceiptPrintout([], png.ToArray(), 80, 8), UsbReceiptProfile.Geos);
        Assert.Equal(new byte[] { 0x1b, 0x40, 0x1b, 0x61, 0 }, result[..5]);
        var first = CheckBand(5, 64);
        Assert.Equal(0x80, first[0]);
        Assert.All(first[1..], value => Assert.Equal(0, value));
        var second = CheckBand(5 + 8 + first.Length, 1);
        Assert.Equal(1, second[^1]);
        Assert.All(second[..^1], value => Assert.Equal(0, value));
        Assert.Equal(5 + 8 + first.Length + 8 + second.Length + 4, result.Length);
        Assert.Equal(new byte[] { 0x1d, 0x56, 66, 0 }, result[^4..]);

        byte[] CheckBand(int offset, ushort rows)
        {
            Assert.Equal(new byte[] { 0x1d, 0x76, 0x30, 0 }, result[offset..(offset + 4)]);
            Assert.Equal(72, BinaryPrimitives.ReadUInt16LittleEndian(result.AsSpan(offset + 4)));
            Assert.Equal(rows, BinaryPrimitives.ReadUInt16LittleEndian(result.AsSpan(offset + 6)));
            return result[(offset + 8)..(offset + 8 + 72 * rows)];
        }
    }

    [Theory]
    [InlineData(256, (int)UsbReceiptCut.None, new byte[] { 0x1b, 0x64, 3 })]
    [InlineData(384, (int)UsbReceiptCut.None, new byte[] { 0x1b, 0x64, 3 })]
    [InlineData(420, (int)UsbReceiptCut.Full, new byte[] { 0x1d, 0x56, 65, 0 })]
    [InlineData(576, (int)UsbReceiptCut.Partial, new byte[] { 0x1d, 0x56, 66, 0 })]
    [InlineData(2048, (int)UsbReceiptCut.Full, new byte[] { 0x1d, 0x56, 65, 0 })]
    public void ReflowsSampleToEachPrintWidthAndEmitsTheConfiguredCut(int widthDots, int cut, byte[] trailer)
    {
        var profile = new UsbReceiptProfile(widthDots, (UsbReceiptCut)cut);
        var receipt = SplitReceiptRenderer.Render(SplitReceipt.Sample(true), profile);
        var data = EscPosReceipt.Encode(receipt, profile);
        Assert.Equal(trailer, data[^trailer.Length..]);
        var expectedBytesPerRow = (widthDots + 7) / 8;
        using var bitmap = SKBitmap.Decode(receipt.PreviewPng);
        var offset = 5;
        var rows = 0;
        while (offset < data.Length - trailer.Length)
        {
            Assert.Equal(expectedBytesPerRow, BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 4)));
            var height = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 6));
            rows += height;
            offset += 8 + expectedBytesPerRow * height;
        }
        Assert.Equal(bitmap.Height, rows);
        Assert.Equal(data.Length - trailer.Length, offset);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscoversGeosWithoutAQueueAndUsesTheSelectedTransport(bool direct)
    {
        const string usbBackend = "/fake/backend/usb";
        var receipt = SplitReceiptRenderer.Render(SplitReceipt.Sample(true));
        var selected = direct ? UsbPrinter : "EPSON";
        string? submittedFile = null;
        using var printer = new CupsReceiptPrinter(usbBackend, (command, _) =>
        {
            if (command.FileName == "/usr/bin/lpstat")
                return Task.FromResult("EPSON\n");
            if (command.ArgumentList.Count == 0)
                return Task.FromResult($"network ipp\ndirect {OtherUsbPrinter} \"Star Micronics TSP100\"\ndirect {UsbPrinter} \"Caysn Thermal Printer\"\n");

            Assert.Null(submittedFile);
            submittedFile = command.ArgumentList.Last();
            var payload = File.ReadAllBytes(submittedFile);
            if (direct)
            {
                Assert.Equal(usbBackend, command.FileName);
                Assert.Equal(UsbPrinter, command.Environment["DEVICE_URI"]);
                Assert.Equal("1", command.ArgumentList[3]);
                Assert.Equal(EscPosReceipt.Encode(receipt, UsbReceiptProfile.Geos), payload);
            }
            else
            {
                Assert.Equal("/usr/bin/lp", command.FileName);
                Assert.Equal(["-d", selected], command.ArgumentList.Take(2));
                Assert.Contains($"media=Custom.80x{receipt.HeightMm:0}mm", command.ArgumentList);
                Assert.Equal(receipt.Pdf, payload);
            }
            return Task.FromResult("");
        });

        Assert.Equal(["EPSON", UsbPrinter, OtherUsbPrinter], await printer.GetPrinterNamesAsync());
        Assert.Contains("Star Micronics TSP100", CupsReceiptPrinter.DisplayName(OtherUsbPrinter), StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("TAR001", CupsReceiptPrinter.DisplayName(OtherUsbPrinter), StringComparison.Ordinal);
        Assert.Equal(0, printer.SetUsbQueueEnabled(false));
        Assert.Equal(direct ? ReceiptSubmission.UsbSent : ReceiptSubmission.SystemQueue, await printer.PrintAsync(selected, receipt));
        Assert.NotNull(submittedFile);
        Assert.False(File.Exists(submittedFile));
    }

    [Fact]
    public async Task DirectPrintingRemainsAvailableWhenQueueDiscoveryFails()
    {
        using var printer = new CupsReceiptPrinter("/fake/backend/usb", (command, _) => command.FileName == "/usr/bin/lpstat"
            ? Task.FromException<string>(new IOException("Queue service unavailable"))
            : Task.FromResult($"direct {UsbPrinter} \"Caysn Thermal Printer\"\n"));
        Assert.Equal([UsbPrinter], await printer.GetPrinterNamesAsync());
    }

    [Fact]
    public async Task UsbQueueWaitsForTheSamePrinterAndSendsInOrderWithoutRetryingAnUnconfirmedJob()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var jobs = Channel.CreateUnbounded<(string Printer, byte[] Payload)>();
        var failures = Channel.CreateUnbounded<string>();
        var firstOfflineProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string devices = "";
        using var printer = new CupsReceiptPrinter("/fake/backend/usb", (command, _) =>
        {
            if (command.ArgumentList.Count == 0)
            {
                var visible = Volatile.Read(ref devices);
                firstOfflineProbe.TrySetResult();
                return Task.FromResult(visible);
            }

            var payload = File.ReadAllBytes(command.ArgumentList.Last());
            jobs.Writer.TryWrite((command.Environment["DEVICE_URI"]!, payload));
            return payload[^2] == 65
                ? Task.FromException<string>(new IOException("З’єднання перервано.")) : Task.FromResult("");
        }, TimeSpan.FromMilliseconds(5));
        printer.QueuedPrintFailed += (job, _) => failures.Writer.TryWrite(job.Description);

        var partial = UsbReceiptProfile.Geos;
        var full = partial with { Cut = UsbReceiptCut.Full };
        var generic = UsbReceiptProfile.Default;
        var wideReceipt = SplitReceiptRenderer.Render(SplitReceipt.Sample(), partial);
        var narrowReceipt = SplitReceiptRenderer.Render(SplitReceipt.Sample(), generic);

        Assert.Equal(ReceiptSubmission.UsbQueued, await printer.PrintAsync(UsbPrinter, wideReceipt with { Description = "first" }, full));
        Assert.Equal(ReceiptSubmission.UsbQueued, await printer.PrintAsync(UsbPrinter, wideReceipt, partial));
        await firstOfflineProbe.Task.WaitAsync(timeout.Token);
        Assert.False(jobs.Reader.TryRead(out _));

        Volatile.Write(ref devices, $"direct {OtherUsbPrinter}\n");
        Assert.Equal(ReceiptSubmission.UsbQueued, await printer.PrintAsync(OtherUsbPrinter, narrowReceipt, generic));
        var otherJob = await jobs.Reader.ReadAsync(timeout.Token);
        Assert.Equal(OtherUsbPrinter, otherJob.Printer);
        Assert.Equal(EscPosReceipt.Encode(narrowReceipt, generic), otherJob.Payload);
        Assert.False(jobs.Reader.TryRead(out _));

        Volatile.Write(ref devices, $"direct {OtherUsbPrinter}\ndirect {UsbPrinter}\n");
        var first = await jobs.Reader.ReadAsync(timeout.Token);
        var second = await jobs.Reader.ReadAsync(timeout.Token);
        Assert.Equal(UsbPrinter, first.Printer);
        Assert.Equal(UsbPrinter, second.Printer);
        Assert.Equal(EscPosReceipt.Encode(wideReceipt, full), first.Payload);
        Assert.Equal(EscPosReceipt.Encode(wideReceipt, partial), second.Payload);
        Assert.Equal("first", await failures.Reader.ReadAsync(timeout.Token));
        Assert.Equal(0, printer.SetUsbQueueEnabled(false));
        Assert.False(jobs.Reader.TryRead(out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisablingOrClosingClearsUnsentReceipts(bool close)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var probing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = Channel.CreateUnbounded<string>();
        using var queue = new UsbReceiptQueue(() =>
        {
            probing.TrySetResult();
            return probe.Task;
        }, job =>
        {
            sent.Writer.TryWrite(job.Description);
            return Task.CompletedTask;
        }, (_, _) => throw new InvalidOperationException(), TimeSpan.FromMilliseconds(5));

        Assert.True(queue.TryEnqueue(new(UsbPrinter, [], "discard")));
        await probing.Task.WaitAsync(timeout.Token);
        if (close)
        {
            queue.Dispose();
            Assert.Throws<IOException>(() => queue.TryEnqueue(new(UsbPrinter, [], "closed")));
        }
        else
        {
            Assert.Equal(1, queue.SetEnabled(false));
            Assert.False(queue.TryEnqueue(new(UsbPrinter, [], "disabled")));
            queue.SetEnabled(true);
            Assert.True(queue.TryEnqueue(new(UsbPrinter, [], "new")));
        }
        probe.SetResult([UsbPrinter]);
        if (!close)
            Assert.Equal("new", await sent.Reader.ReadAsync(timeout.Token));
        Assert.False(sent.Reader.TryRead(out _));
    }
}
