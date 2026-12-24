using SkiaSharp;

namespace PunchDesk.Reports;

internal static class ProtocolLogo
{
    private const int MaxFileBytes = 10 * 1024 * 1024;
    private const int MaxSourcePixels = 24_000_000;
    private const int MaxLogoSide = 600;

    internal static async Task<byte[]> ReadAsync(Stream source)
    {
        using var input = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await source.ReadAsync(buffer)) > 0)
        {
            if (input.Length + read > MaxFileBytes)
                throw new InvalidDataException("Виберіть логотип розміром до 10 МБ.");
            input.Write(buffer, 0, read);
        }

        input.Position = 0;
        using var codec = SKCodec.Create(input);
        if (codec is null || codec.EncodedFormat is not (SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg))
            throw new InvalidDataException("Виберіть коректне зображення PNG або JPEG.");
        var info = codec.Info;
        if ((long)info.Width * info.Height > MaxSourcePixels)
            throw new InvalidDataException("Роздільність логотипа має бути до 24 мегапікселів.");

        using var bitmap = new SKBitmap(new SKImageInfo(info.Width, info.Height));
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success)
            throw new InvalidDataException("Не вдалося прочитати зображення.");

        var scale = Math.Min(1d, (double)MaxLogoSide / Math.Max(info.Width, info.Height));
        using var resized = scale < 1
            ? bitmap.Resize(new SKImageInfo(Math.Max(1, (int)Math.Round(info.Width * scale)),
                Math.Max(1, (int)Math.Round(info.Height * scale))), new SKSamplingOptions(SKFilterMode.Linear))
                ?? throw new InvalidDataException("Не вдалося зменшити зображення логотипа.")
            : null;
        using var image = SKImage.FromBitmap(resized ?? bitmap);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidDataException("Не вдалося зберегти зображення логотипа.");
        return png.ToArray();
    }
}
