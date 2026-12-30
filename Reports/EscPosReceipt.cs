using System.Buffers.Binary;
using SkiaSharp;

namespace PunchDesk.Reports;

internal static class EscPosReceipt
{
    private const int PrintWidth = 576; // GEOS RP-3101, 72 mm at 8 dots/mm.
    private const int BandHeight = 64;
    private const int BytesPerRow = PrintWidth / 8;

    internal static byte[] Encode(ReceiptPrintout receipt)
    {
        using var bitmap = SKBitmap.Decode(receipt.PreviewPng);
        if (bitmap is null || bitmap.Width < PrintWidth || bitmap.Height == 0)
            throw new IOException("Не вдалося підготувати растр чека для принтера GEOS.");

        // PreviewPng is rendered at 203 dpi. Crop the paper margins to keep the original dot density.
        var left = (bitmap.Width - PrintWidth) / 2;
        var pixels = bitmap.Pixels;
        using var output = new MemoryStream();
        output.Write([0x1b, 0x40, 0x1b, 0x61, 0]); // Initialize and left-align the image.
        Span<byte> header = [0x1d, 0x76, 0x30, 0, 0, 0, 0, 0]; // GS v 0, normal raster size.
        BinaryPrimitives.WriteUInt16LittleEndian(header[4..], BytesPerRow);
        var band = new byte[BandHeight * BytesPerRow];
        for (var top = 0; top < bitmap.Height; top += BandHeight)
        {
            var rows = Math.Min(BandHeight, bitmap.Height - top);
            var length = rows * BytesPerRow;
            Array.Clear(band, 0, length);
            for (var y = 0; y < rows; y++)
            {
                var row = pixels.AsSpan((top + y) * bitmap.Width, bitmap.Width);
                for (var x = 0; x < row.Length; x++)
                {
                    if (!PrintsBlack(row[x]))
                        continue;
                    var dot = x - left;
                    if (dot < 0 || dot >= PrintWidth)
                        throw new IOException("Текст чека виходить за межі 72 мм друку GEOS.");
                    band[y * BytesPerRow + dot / 8] |= (byte)(0x80 >> (dot % 8));
                }
            }
            BinaryPrimitives.WriteUInt16LittleEndian(header[6..], (ushort)rows);
            output.Write(header);
            output.Write(band, 0, length);
        }

        output.Write([0x1d, 0x56, 66, 0]); // Feed to the cutter and make a partial cut.
        return output.ToArray();
    }

    private static bool PrintsBlack(SKColor pixel)
    {
        var gray = (299 * pixel.Red + 587 * pixel.Green + 114 * pixel.Blue) / 1000;
        return (255 - gray) * pixel.Alpha > (255 - 160) * 255;
    }
}
