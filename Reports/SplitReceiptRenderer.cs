using SkiaSharp;

namespace PunchDesk.Reports;

internal sealed record ReceiptPrintout(byte[] Pdf, byte[] PreviewPng, double WidthMm, double HeightMm);

internal static class SplitReceiptRenderer
{
    private const double WidthMm = 80;
    private const float PointsPerMm = 72f / 25.4f;
    private const float Width = (float)WidthMm * PointsPerMm;
    private const float Margin = 5 * PointsPerMm;
    private const float PreviewScale = 203f / 72;

    internal static ReceiptPrintout Render(SplitReceipt receipt)
    {
        using var regular = LoadTypeface("Regular");
        using var bold = LoadTypeface("Bold");
        using var body = new SKFont(regular, 9);
        using var emphasis = new SKFont(bold, 9);
        using var heading = new SKFont(bold, 12);
        using var ink = new SKPaint { Color = SKColors.Black, IsAntialias = true, StrokeWidth = .65f };
        using var recording = new SKPictureRecorder();
        var canvas = recording.BeginRecording(new SKRect(0, 0, Width, int.MaxValue));
        var y = Margin;
        WriteWrapped(receipt.Competition, heading, 15);
        if (receipt.IsTest)
            WriteWrapped("Тестові дані", emphasis, 13);
        y += 3;
        WriteWrapped(receipt.Participant, heading, 15);
        WriteWrapped(receipt.ClassAndCourse, body, 12);
        WriteWrapped($"Чип {receipt.Chip}", body, 12);
        Rule();
        WriteWrapped($"Старт {receipt.Start}    Фініш {receipt.Finish}", body, 13);
        WriteWrapped($"Результат {receipt.Elapsed ?? "-"} · {receipt.Status}", emphasis, 13);
        Rule();
        Cell("КП", Margin, emphasis);
        Cell("Від старту", 91, emphasis, SKTextAlign.Right);
        Cell("Перегін", 134, emphasis, SKTextAlign.Right);
        Cell("Звірка", 142, emphasis);
        y += 14;
        foreach (var row in receipt.Rows)
        {
            Cell(row.Elapsed ?? "-", 91, body, SKTextAlign.Right);
            Cell(row.Split ?? "-", 134, body, SKTextAlign.Right);
            Cell(row.Issue ?? "", 142, body);
            WriteWrapped(row.Control, body, 12, 40);
        }

        var height = (float)Math.Ceiling((y + Margin) / PointsPerMm) * PointsPerMm;
        using var picture = recording.EndRecording();
        using var pdf = new MemoryStream();
        using (var document = SKDocument.CreatePdf(pdf))
        {
            document.BeginPage(Width, height).DrawPicture(picture);
            document.EndPage();
            document.Close();
        }

        using var surface = SKSurface.Create(new SKImageInfo((int)Math.Ceiling(Width * PreviewScale), (int)Math.Ceiling(height * PreviewScale)));
        surface.Canvas.Clear(SKColors.White);
        surface.Canvas.Scale(PreviewScale);
        surface.Canvas.DrawPicture(picture);
        using var image = surface.Snapshot();
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        return new ReceiptPrintout(pdf.ToArray(), png.ToArray(), WidthMm, Math.Round(height / PointsPerMm));

        void Cell(string value, float x, SKFont font, SKTextAlign alignment = SKTextAlign.Left) =>
            canvas.DrawText(value, x, y + font.Size, alignment, font, ink);

        void Rule()
        {
            y += 4;
            canvas.DrawLine(Margin, y, Width - Margin, y, ink);
            y += 7;
        }

        void WriteWrapped(string value, SKFont font, float lineHeight, float maxWidth = Width - Margin * 2)
        {
            if (string.IsNullOrWhiteSpace(value))
                return;

            var remaining = value.AsSpan().Trim();
            while (!remaining.IsEmpty)
            {
                var length = font.BreakText(remaining, maxWidth, out _);
                var end = length == remaining.Length ? length : remaining[..length].LastIndexOf(' ');
                if (end <= 0)
                    end = Math.Max(1, length);
                Cell(remaining[..end].ToString().TrimEnd(), Margin, font);
                y += lineHeight;
                remaining = remaining[end..].TrimStart();
            }
        }
    }

    private static SKTypeface LoadTypeface(string weight) => SKTypeface.FromStream(typeof(SplitReceiptRenderer).Assembly
        .GetManifestResourceStream($"PunchDesk.Reports.Fonts.LiberationSans-{weight}.ttf")!);
}
