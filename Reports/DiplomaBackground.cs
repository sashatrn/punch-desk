using SkiaSharp;

namespace PunchDesk.Reports;

internal static class DiplomaBackground
{
    private const int MaxFileBytes = 20 * 1024 * 1024;
    private const int MaxSourcePixels = 40_000_000;

    internal static async Task<byte[]> ReadAsync(Stream stream)
    {
        using var bytes = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer)) != 0)
        {
            if (bytes.Length + read > MaxFileBytes)
                throw new InvalidDataException("Виберіть фон розміром до 20 МБ.");
            bytes.Write(buffer, 0, read);
        }

        var background = bytes.ToArray();
        using var decoded = Decode(background);
        return background;
    }

    internal static SKBitmap Decode(byte[] background)
    {
        using var input = new MemoryStream(background);
        using var codec = SKCodec.Create(input);
        if (codec is null || codec.EncodedFormat is not (SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg))
            throw new InvalidDataException("Виберіть коректне зображення PNG або JPEG.");

        var info = codec.Info;
        if ((long)info.Width * info.Height > MaxSourcePixels)
            throw new InvalidDataException("Роздільність фону має бути до 40 мегапікселів.");

        var alpha = info.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Premul;
        var bitmap = new SKBitmap(new SKImageInfo(info.Width, info.Height, SKColorType.Rgba8888, alpha));
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) == SKCodecResult.Success)
            return bitmap;

        bitmap.Dispose();
        throw new InvalidDataException("Не вдалося прочитати зображення фону диплома.");
    }
}
