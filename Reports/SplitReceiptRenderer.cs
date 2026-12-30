using SkiaSharp;

namespace PunchDesk.Reports;

internal sealed record ReceiptPrintout(byte[] Pdf, byte[] PreviewPng, double WidthMm, double HeightMm, string Description = "Чек сплітів");

internal static class SplitReceiptRenderer
{
    private const double DefaultWidthMm = 80;
    private const float PointsPerMm = 72f / 25.4f;
    private const float DefaultWidth = (float)DefaultWidthMm * PointsPerMm;
    private const float Margin = 5 * PointsPerMm;
    private const float PreviewScale = 203f / 72;

    internal static ReceiptPrintout Render(SplitReceipt receipt, UsbReceiptProfile? profile = null)
    {
        // Leave paper margins around the exact printable dot width used by ESC/POS.
        var widthMm = profile is null || profile.WidthDots == UsbReceiptProfile.Geos.WidthDots
            ? DefaultWidthMm : profile.WidthDots * 25.4 / 203 + 8;
        var width = (float)widthMm * PointsPerMm;
        var contentWidth = width - 2 * Margin;
        var columnScale = contentWidth / (DefaultWidth - 2 * Margin);
        var elapsedRight = Margin + (124 - Margin) * columnScale;
        var splitRight = Margin + (168 - Margin) * columnScale;
        var paceRight = width - Margin;
        var controlWidth = 62 * columnScale;
        const float columnGap = 3;
        var elapsedWidth = elapsedRight - Margin - controlWidth - columnGap;
        var splitWidth = splitRight - elapsedRight - columnGap;
        var paceWidth = paceRight - splitRight - columnGap;

        using var regular = LoadTypeface("Regular");
        using var bold = LoadTypeface("Bold");
        using var body = new SKFont(regular, 9);
        using var emphasis = new SKFont(bold, 9);
        using var heading = new SKFont(bold, 12);
        using var footer = new SKFont(regular, 7);
        using var ink = new SKPaint { Color = SKColors.Black, IsAntialias = true, StrokeWidth = .65f };
        using var recording = new SKPictureRecorder();
        var canvas = recording.BeginRecording(new SKRect(0, 0, width, int.MaxValue));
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
        RightCell("Від старту", elapsedRight, elapsedWidth, emphasis);
        RightCell("Перегін", splitRight, splitWidth, emphasis);
        RightCell("хв/км", paceRight, paceWidth, emphasis);
        y += 14;
        foreach (var row in receipt.Rows)
        {
            RightCell(row.Elapsed ?? "-", elapsedRight, elapsedWidth, body);
            RightCell(row.Split ?? "-", splitRight, splitWidth, body);
            RightCell(row.Pace ?? "-", paceRight, paceWidth, body);
            WriteWrapped(row.ControlLabel, body, 12, controlWidth);
        }
        var legend = receipt.Legend;
        if (legend.Length > 0)
        {
            y += 3;
            WriteWrapped(legend, body, 12);
        }
        if (receipt.Standings is { } standings)
        {
            Rule();
            WriteWrapped($"{standings.Group} · Станом на {standings.AsOf}", body, 12);
            WriteWrapped($"Місце: {standings.Place?.ToString() ?? "—"}", emphasis, 14);
            if (standings.Leaders.Count > 0)
            {
                y += 3;
                WriteWrapped("Перші 3 у групі", emphasis, 12);
                foreach (var leader in standings.Leaders)
                {
                    RightCell(leader.Time, paceRight, 40, body);
                    WriteWrapped($"{leader.Place}  {leader.Name}", body, 12, contentWidth - 46);
                }
            }
        }
        y += 8;
        Cell("Зроблено у Відмітка", width / 2, footer, SKTextAlign.Center);
        y += 10;

        var height = (float)Math.Ceiling((y + Margin) / PointsPerMm) * PointsPerMm;
        using var picture = recording.EndRecording();
        using var pdf = new MemoryStream();
        using (var document = SKDocument.CreatePdf(pdf))
        {
            document.BeginPage(width, height).DrawPicture(picture);
            document.EndPage();
            document.Close();
        }

        using var surface = SKSurface.Create(new SKImageInfo((int)Math.Ceiling(width * PreviewScale), (int)Math.Ceiling(height * PreviewScale)));
        surface.Canvas.Clear(SKColors.White);
        surface.Canvas.Scale(PreviewScale);
        surface.Canvas.DrawPicture(picture);
        using var image = surface.Snapshot();
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        return new ReceiptPrintout(pdf.ToArray(), png.ToArray(), widthMm, Math.Round(height / PointsPerMm),
            receipt.IsTest ? "Тестовий чек" : $"Спліти для чипа {receipt.Chip}");

        void Cell(string value, float x, SKFont font, SKTextAlign alignment = SKTextAlign.Left) =>
            canvas.DrawText(value, x, y + font.Size, alignment, font, ink);

        void RightCell(string value, float right, float maxWidth, SKFont font)
        {
            var textWidth = font.MeasureText(value);
            if (textWidth <= maxWidth)
            {
                Cell(value, right, font, SKTextAlign.Right);
                return;
            }

            using var fitted = new SKFont(font.Typeface, font.Size * maxWidth / textWidth);
            canvas.DrawText(value, right, y + font.Size, SKTextAlign.Right, fitted, ink);
        }

        void Rule()
        {
            y += 4;
            canvas.DrawLine(Margin, y, paceRight, y, ink);
            y += 7;
        }

        void WriteWrapped(string value, SKFont font, float lineHeight, float? maxWidth = null)
        {
            if (string.IsNullOrWhiteSpace(value))
                return;

            var remaining = value.AsSpan().Trim();
            while (!remaining.IsEmpty)
            {
                var length = font.BreakText(remaining, maxWidth ?? contentWidth, out _);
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
