using System.Buffers.Binary;
using PunchDesk.Reports;
using SkiaSharp;
using Xunit;

namespace PunchDesk.Tests;

public sealed class EscPosReceiptTests
{
    internal const string UsbPrinter = "usb://Caysn/Thermal%20Printer?serial=GEOS001";

    [Fact]
    public void PreservesTheRasterAtFullResolutionAndCutsOnceAfterTheLastBand()
    {
        using var bitmap = new SKBitmap(640, 65);
        bitmap.Erase(SKColors.White);
        bitmap.SetPixel(32, 0, SKColors.Black);
        bitmap.SetPixel(607, 64, SKColors.Black);
        using var image = SKImage.FromBitmap(bitmap);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);

        var result = EscPosReceipt.Encode(new ReceiptPrintout([], png.ToArray(), 80, 8));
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
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscoversGeosWithoutAQueueAndUsesTheSelectedTransport(bool direct)
    {
        const string usbBackend = "/fake/backend/usb";
        var receipt = SplitReceiptRenderer.Render(SplitReceipt.Sample(true));
        var selected = direct ? UsbPrinter : "EPSON";
        string? submittedFile = null;
        var printer = new CupsReceiptPrinter(usbBackend, (command, _) =>
        {
            if (command.FileName == "/usr/bin/lpstat")
                return Task.FromResult("EPSON\n");
            if (command.ArgumentList.Count == 0)
                return Task.FromResult($"network ipp\ndirect usb://Epson/Other \"Epson\"\ndirect {UsbPrinter} \"Caysn Thermal Printer\"\n");

            Assert.Null(submittedFile);
            submittedFile = command.ArgumentList.Last();
            var payload = File.ReadAllBytes(submittedFile);
            if (direct)
            {
                Assert.Equal(usbBackend, command.FileName);
                Assert.Equal(UsbPrinter, command.Environment["DEVICE_URI"]);
                Assert.Equal("1", command.ArgumentList[3]);
                Assert.Equal(EscPosReceipt.Encode(receipt), payload);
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

        Assert.Equal(["EPSON", UsbPrinter], await printer.GetPrinterNamesAsync());
        await printer.PrintAsync(selected, receipt);
        Assert.NotNull(submittedFile);
        Assert.False(File.Exists(submittedFile));
    }

    [Fact]
    public async Task DirectPrintingRemainsAvailableWhenQueueDiscoveryFails()
    {
        var printer = new CupsReceiptPrinter("/fake/backend/usb", (command, _) => command.FileName == "/usr/bin/lpstat"
            ? Task.FromException<string>(new IOException("Queue service unavailable"))
            : Task.FromResult($"direct {UsbPrinter} \"Caysn Thermal Printer\"\n"));
        Assert.Equal([UsbPrinter], await printer.GetPrinterNamesAsync());
    }
}
