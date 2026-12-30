using System.Buffers.Binary;
using SkiaSharp;

namespace PunchDesk.Reports;

internal enum UsbReceiptCut { None, Partial, Full }

internal sealed record UsbReceiptProfile(int WidthDots, UsbReceiptCut Cut)
{
    internal const int MinWidth = 256;
    internal const int MaxWidth = 2048;
    internal static readonly UsbReceiptProfile Geos = new(576, UsbReceiptCut.Partial);
    internal static readonly UsbReceiptProfile Default = new(384, UsbReceiptCut.None);

    internal bool IsValid => WidthDots is >= MinWidth and <= MaxWidth && Enum.IsDefined(Cut);
}

internal static class EscPosReceipt
{
    private const int BandHeight = 64;

    internal static byte[] Encode(ReceiptPrintout receipt, UsbReceiptProfile profile)
    {
        if (!profile.IsValid)
            throw new IOException("Перевірте ширину друку та режим обрізання USB-принтера.");

        var printWidth = profile.WidthDots;
        var bytesPerRow = (printWidth + 7) / 8;
        using var bitmap = SKBitmap.Decode(receipt.PreviewPng);
        if (bitmap is null || bitmap.Width < printWidth || bitmap.Height == 0)
            throw new IOException("Не вдалося підготувати растр чека для USB-принтера.");

        // PreviewPng is rendered at 203 dpi. Crop the paper margins to keep the original dot density.
        var left = (bitmap.Width - printWidth) / 2;
        var pixels = bitmap.Pixels;
        using var output = new MemoryStream();
        output.Write([0x1b, 0x40, 0x1b, 0x61, 0]); // Initialize and left-align the image.
        Span<byte> header = [0x1d, 0x76, 0x30, 0, 0, 0, 0, 0]; // GS v 0, normal raster size.
        BinaryPrimitives.WriteUInt16LittleEndian(header[4..], (ushort)bytesPerRow);
        var band = new byte[BandHeight * bytesPerRow];
        for (var top = 0; top < bitmap.Height; top += BandHeight)
        {
            var rows = Math.Min(BandHeight, bitmap.Height - top);
            var length = rows * bytesPerRow;
            Array.Clear(band, 0, length);
            for (var y = 0; y < rows; y++)
            {
                var row = pixels.AsSpan((top + y) * bitmap.Width, bitmap.Width);
                for (var x = 0; x < row.Length; x++)
                {
                    if (!PrintsBlack(row[x]))
                        continue;
                    var dot = x - left;
                    if (dot < 0 || dot >= printWidth)
                        throw new IOException("Текст чека виходить за межі налаштованої ширини друку.");
                    band[y * bytesPerRow + dot / 8] |= (byte)(0x80 >> (dot % 8));
                }
            }
            BinaryPrimitives.WriteUInt16LittleEndian(header[6..], (ushort)rows);
            output.Write(header);
            output.Write(band, 0, length);
        }

        if (profile.Cut == UsbReceiptCut.None)
            output.Write([0x1b, 0x64, 3]); // Feed to expose the end of the receipt for manual tearing.
        else
            output.Write([0x1d, 0x56, profile.Cut == UsbReceiptCut.Full ? (byte)65 : (byte)66, 0]);
        return output.ToArray();
    }

    private static bool PrintsBlack(SKColor pixel)
    {
        var gray = (299 * pixel.Red + 587 * pixel.Green + 114 * pixel.Blue) / 1000;
        return (255 - gray) * pixel.Alpha > (255 - 160) * 255;
    }
}
