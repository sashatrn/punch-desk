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
        const float elapsedRight = 124;
        const float splitRight = 168;
        const float paceRight = Width - Margin;
        const float controlWidth = 62;
        const float columnGap = 3;

        using var regular = LoadTypeface("Regular");
        using var bold = LoadTypeface("Bold");
        using var body = new SKFont(regular, 9);
        using var emphasis = new SKFont(bold, 9);
        using var heading = new SKFont(bold, 12);
        using var footer = new SKFont(regular, 8);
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
        Cell("Від старту", elapsedRight, emphasis, SKTextAlign.Right);
        Cell("Перегін", splitRight, emphasis, SKTextAlign.Right);
        Cell("хв/км", paceRight, emphasis, SKTextAlign.Right);
        y += 14;
        foreach (var row in receipt.Rows)
        {
            NumberCell(row.Elapsed ?? "-", elapsedRight, elapsedRight - Margin - controlWidth - columnGap);
            NumberCell(row.Split ?? "-", splitRight, splitRight - elapsedRight - columnGap);
            NumberCell(row.Pace ?? "-", paceRight, paceRight - splitRight - columnGap);
            WriteWrapped(row.ControlLabel, body, 12, controlWidth);
        }
        var legend = receipt.Legend;
        if (legend.Length > 0)
        {
            y += 3;
            WriteWrapped(legend, body, 12);
        }
        if (receipt.Rows.Any(row => row.Pace is not null))
        {
            y += 3;
            WriteWrapped("Темп між фактичними відмітками по прямій", body, 12);
        }
        if (receipt.Standings is { } standings)
        {
            Rule();
            WriteWrapped($"{standings.Group} · Станом на {standings.AsOf}", body, 12);
            WriteWrapped($"Місце зараз: {standings.Place?.ToString() ?? "—"}", emphasis, 14);
            if (standings.Leaders.Count > 0)
            {
                y += 3;
                WriteWrapped("Перші 3 у групі", emphasis, 12);
                foreach (var leader in standings.Leaders)
                {
                    NumberCell(leader.Time, Width - Margin, 40);
                    WriteWrapped($"{leader.Place}  {leader.Name}", body, 12, Width - Margin * 2 - 46);
                }
            }
        }
        y += 8;
        Cell("Зроблено у Відмітка", Width / 2, footer, SKTextAlign.Center);
        y += 10;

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

        void NumberCell(string value, float right, float maxWidth)
        {
            var width = body.MeasureText(value);
            if (width <= maxWidth)
            {
                Cell(value, right, body, SKTextAlign.Right);
                return;
            }

            using var fitted = new SKFont(regular, body.Size * maxWidth / width);
            canvas.DrawText(value, right, y + body.Size, SKTextAlign.Right, fitted, ink);
        }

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
