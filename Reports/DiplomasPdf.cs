using System.Globalization;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using SkiaSharp;

namespace PunchDesk.Reports;

internal static class DiplomasPdf
{
    internal static byte[] Create(IReadOnlyList<DiplomaEntry> entries, DiplomaLayout layout, byte[]? background = null)
    {
        if (entries.Count == 0)
            throw new InvalidOperationException("У вибраному заліку ще немає призерів.");

        using var document = new PdfDocument();
        document.Info.Title = "Дипломи призерів";
        var sheet = new Sheet(layout);
        var brush = new XSolidBrush(sheet.Color);
        using var imageStream = background is null ? null : CreatePdfBackground(background);
        using var image = imageStream is null ? null : XImage.FromStream(imageStream);

        foreach (var entry in entries)
        {
            var page = document.AddPage();
            page.Width = XUnit.FromPoint(sheet.Width);
            page.Height = XUnit.FromPoint(sheet.Height);
            using var graphics = XGraphics.FromPdfPage(page);
            if (image is not null)
            {
                var bounds = sheet.BackgroundBounds(image.PixelWidth, image.PixelHeight);
                graphics.DrawImage(image, bounds.X, bounds.Y, bounds.Width, bounds.Height);
            }

            foreach (var line in sheet.PositionLines(graphics, entry))
                graphics.DrawString(line.Text, line.Field.Font, brush, line.Origin, XStringFormats.BaseLineLeft);
        }

        return ReportPdf.Render(document);
    }

    private static MemoryStream CreatePdfBackground(byte[] background)
    {
        // The PDF encoder takes a true-color PNG. Decode indexed PNG and CMYK JPEG at their original resolution.
        using var pixels = DiplomaBackground.Decode(background);
        using var image = SKImage.FromBitmap(pixels);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidDataException("Не вдалося підготувати фон диплома для PDF.");
        return new MemoryStream(png.ToArray());
    }

    internal static byte[] CreatePreview(DiplomaEntry entry, DiplomaLayout layout, byte[]? background)
    {
        var sheet = new Sheet(layout);
        using var measure = XGraphics.CreateMeasureContext(new XSize(sheet.Width, sheet.Height),
            XGraphicsUnit.Point, XPageDirection.Downwards);
        var scale = 1400 / Math.Max(sheet.Width, sheet.Height);
        using var surface = SKSurface.Create(new SKImageInfo((int)Math.Ceiling(sheet.Width * scale),
            (int)Math.Ceiling(sheet.Height * scale)));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.White);
        canvas.Scale((float)scale);
        if (background is not null)
        {
            using var image = SKImage.FromEncodedData(background)
                ?? throw new InvalidDataException("Не вдалося прочитати фон диплома.");
            var bounds = sheet.BackgroundBounds(image.Width, image.Height);
            canvas.DrawImage(image, new SKRect((float)bounds.Left, (float)bounds.Top, (float)bounds.Right, (float)bounds.Bottom),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        }

        using var paint = new SKPaint { Color = new SKColor(sheet.Color.R, sheet.Color.G, sheet.Color.B), IsAntialias = true };
        foreach (var field in sheet.PositionLines(measure, entry).GroupBy(line => line.Field))
        {
            using var stream = ReportPdf.OpenFont(field.Key.FaceName);
            using var typeface = SKTypeface.FromStream(stream);
            using var font = new SKFont(typeface, (float)field.Key.Font.Size) { Subpixel = true };
            foreach (var line in field)
                canvas.DrawText(line.Text, (float)line.Origin.X, (float)line.Origin.Y, SKTextAlign.Left, font, paint);
        }

        using var preview = surface.Snapshot();
        using var png = preview.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    private sealed class Sheet(DiplomaLayout layout)
    {
        internal double Width { get; } = Millimeters(layout.Width);
        internal double Height { get; } = Millimeters(layout.Height);
        internal XColor Color { get; } = ReadColor(layout.Color);

        private readonly RenderField _name = CreateField(layout, layout.ParticipantName, "ПІБ");
        private readonly RenderField _team = CreateField(layout, layout.TeamName, "Команда");
        private readonly RenderField _group = CreateField(layout, layout.ClassName, "Група");
        private readonly RenderField _place = CreateField(layout, layout.Place, "Місце");

        internal XRect BackgroundBounds(int pixelsWide, int pixelsHigh)
        {
            var scale = Math.Max(Width / pixelsWide, Height / pixelsHigh);
            var width = pixelsWide * scale;
            var height = pixelsHigh * scale;
            return new XRect((Width - width) / 2, (Height - height) / 2, width, height);
        }

        private static RenderField CreateField(DiplomaLayout layout, DiplomaField field, string label)
        {
            var family = layout.FontFamily == DiplomaLayout.ShantellSans && field.FontWeight is >= 550 and < 650
                ? DiplomaLayout.ShantellSemibold
                : layout.FontFamily;
            var bold = layout.FontFamily == DiplomaLayout.ShantellSans ? field.FontWeight >= 650 : field.FontWeight >= 600;
            var font = ReportPdf.CreateFont(family, field.FontSize, bold ? XFontStyleEx.Bold : XFontStyleEx.Regular);
            var face = ReportPdf.ResolveFontFace(family, bold)!;
            return new RenderField(field, font, face, label);
        }

        internal IEnumerable<PositionedLine> PositionLines(XGraphics graphics, DiplomaEntry entry)
        {
            var showTeam = layout.ShowTeamNameWithoutParticipant && string.IsNullOrWhiteSpace(entry.ParticipantName);
            return PositionField(graphics, _name, entry.ParticipantName)
                .Concat(PositionField(graphics, _team, entry.TeamName, showTeam))
                .Concat(PositionField(graphics, _group, entry.ClassName))
                .Concat(PositionField(graphics, _place, entry.Place.ToString(CultureInfo.InvariantCulture)));
        }

        private IEnumerable<PositionedLine> PositionField(XGraphics graphics, RenderField field, string value,
            bool showWhenNoParticipant = false)
        {
            if ((!field.Layout.Enabled && !showWhenNoParticipant) || string.IsNullOrWhiteSpace(value))
                yield break;

            var x = Millimeters(field.Layout.X);
            var bottom = Millimeters(field.Layout.Y);
            var width = Millimeters(field.Layout.Width);
            var lines = Wrap(graphics, field.Font, value.Trim(), width).ToArray();
            var lineHeight = field.Font.Size * 1.08;
            if (x + width > Width + 0.001 || bottom > Height || lines.Length * lineHeight > bottom)
                throw new InvalidOperationException($"Поле «{field.Label}» для «{value}» виходить за межі диплома.");

            // Match the iof-reports line box. Its bottom edge is anchored at y from the top of the page.
            var metrics = field.Font.Metrics;
            var ascentMinusDescent = field.Font.Size * (metrics.Ascent - Math.Abs(metrics.Descent)) / metrics.UnitsPerEm;
            var baseline = bottom - (lines.Length - 1) * lineHeight - (lineHeight - ascentMinusDescent) / 2;
            foreach (var line in lines)
            {
                var space = width - graphics.MeasureString(line, field.Font).Width;
                var offset = field.Layout.Align switch { "right" => space, "center" => space / 2, _ => 0 };
                if (line.Length > 0)
                    yield return new PositionedLine(field, line, new XPoint(x + offset, baseline));
                baseline += lineHeight;
            }
        }
    }

    private static IEnumerable<string> Wrap(XGraphics graphics, XFont font, string value, double width)
    {
        foreach (var paragraph in value.ReplaceLineEndings("\n").Split('\n'))
        {
            var text = paragraph.Trim();
            if (text.Length == 0)
            {
                yield return "";
                continue;
            }

            while (graphics.MeasureString(text, font).Width > width)
            {
                var end = 0;
                var previousSpace = 0;
                foreach (var next in StringInfo.ParseCombiningCharacters(text).Skip(1))
                {
                    if (graphics.MeasureString(text[..next], font).Width > width)
                        break;
                    end = next;
                    if (char.IsWhiteSpace(text[next]))
                        previousSpace = next;
                }
                if (end == 0)
                    throw new InvalidOperationException($"«{text}» не вміщується за шириною поля. Збільште ширину або зменште шрифт.");

                var split = previousSpace > 0 ? previousSpace : end;
                yield return text[..split].TrimEnd();
                text = text[split..].TrimStart();
            }

            if (text.Length > 0)
                yield return text;
        }
    }

    private static XColor ReadColor(string color)
    {
        if (color.Length == 4)
            color = $"#{color[1]}{color[1]}{color[2]}{color[2]}{color[3]}{color[3]}";
        var rgb = int.Parse(color.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return XColor.FromArgb((rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255);
    }

    private static double Millimeters(double value) => XUnit.FromMillimeter(value).Point;

    private sealed record RenderField(DiplomaField Layout, XFont Font, string FaceName, string Label);
    private sealed record PositionedLine(RenderField Field, string Text, XPoint Origin);
}
