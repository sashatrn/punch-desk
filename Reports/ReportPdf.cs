using System.Globalization;
using System.Text.RegularExpressions;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PunchDesk.Data;

namespace PunchDesk.Reports;

internal static class ReportPdf
{
    internal const string FontFamily = "Liberation Sans";
    internal static readonly Unit ContentWidth = Unit.FromMillimeter(180);

    static ReportPdf()
    {
        GlobalFontSettings.FontResolver = new ReportFontResolver();
        MigraDoc.PredefinedFontsAndChars.ErrorFontName = FontFamily;
    }

    internal static byte[] Render(Document document)
    {
        var renderer = new PdfDocumentRenderer { Document = document };
        renderer.RenderDocument();
        using var pdf = renderer.PdfDocument;
        return Render(pdf);
    }

    internal static byte[] Render(PdfDocument pdf)
    {
        using var output = new MemoryStream();
        pdf.Save(output, closeStream: false);
        return output.ToArray();
    }

    internal static XFont CreateFont(string name, double size, XFontStyleEx style) => new(name, size, style);

    internal static string? ResolveFontFace(string familyName, bool bold) => familyName switch
    {
        _ when familyName.Equals(FontFamily, StringComparison.OrdinalIgnoreCase) =>
            bold ? "LiberationSans-Bold" : "LiberationSans-Regular",
        DiplomaLayout.ShantellSans => bold ? "ShantellSans-Bold" : "ShantellSans-Regular",
        DiplomaLayout.ShantellSemibold => "ShantellSans-SemiBold",
        _ => null
    };

    internal static Stream OpenFont(string faceName) =>
        typeof(ReportPdf).Assembly.GetManifestResourceStream($"PunchDesk.Reports.Fonts.{faceName}.ttf")
        ?? throw new InvalidOperationException($"Не вдалося завантажити шрифт для PDF ({faceName}).");

    internal static Document CreateDocument(string title, string subject)
    {
        var document = new Document();
        document.Info.Title = title;
        document.Info.Subject = subject;
        var normal = document.Styles[StyleNames.Normal]!;
        normal.Font.Name = FontFamily;
        normal.Font.Size = Unit.FromPoint(10);
        normal.Font.Color = new Color(17, 17, 17);

        var section = document.AddSection();
        var setup = section.PageSetup;
        setup.PageFormat = PageFormat.A4;
        setup.LeftMargin = setup.RightMargin = Unit.FromMillimeter(15);
        setup.TopMargin = setup.BottomMargin = Unit.FromMillimeter(20);
        setup.FooterDistance = Unit.FromMillimeter(10);

        var footer = section.Footers.Primary.AddParagraph("Сторінка ");
        footer.Format.Font.Size = Unit.FromPoint(9);
        footer.Format.Alignment = ParagraphAlignment.Center;
        footer.AddPageField();
        footer.AddText(" з ");
        footer.AddNumPagesField();

        return document;
    }

    internal static void AddWrappedText(Paragraph paragraph, string value, double width, XGraphics measure, XFont font)
    {
        // MigraDoc wraps at spaces. Put explicit line breaks inside words that cannot fit within a column.
        var cursor = 0;
        if (measure.MeasureString(value, font).Width > width)
        {
            foreach (Match word in Regex.Matches(value, @"\S+"))
            {
                if (measure.MeasureString(word.Value, font).Width <= width)
                    continue;

                var textElements = StringInfo.ParseCombiningCharacters(word.Value);
                var lineStart = word.Index;
                for (var index = 1; index < textElements.Length; index++)
                {
                    var nextEnd = index + 1 < textElements.Length ? textElements[index + 1] : word.Length;
                    if (measure.MeasureString(value[lineStart..(word.Index + nextEnd)], font).Width <= width)
                        continue;

                    lineStart = word.Index + textElements[index];
                    paragraph.AddText(value[cursor..lineStart]);
                    paragraph.AddLineBreak();
                    cursor = lineStart;
                }
            }
        }

        paragraph.AddText(value[cursor..]);
    }

    internal static (DocumentElements Text, Unit Width) ProtocolHeading(Section section, Unit width, PdfAppearance? appearance)
    {
        if (appearance is null || (appearance.LeftLogo is null && appearance.RightLogo is null))
            return (section.Elements, width);

        var table = section.AddTable();
        table.Rows.LeftIndent = Unit.Zero;
        table.LeftPadding = table.RightPadding = Unit.Zero;
        table.AddColumn(Unit.FromMillimeter(32));
        var center = table.AddColumn(Unit.FromPoint(width.Point - Unit.FromMillimeter(64).Point));
        table.AddColumn(Unit.FromMillimeter(32));
        var row = table.AddRow();
        row.BottomPadding = Unit.FromMillimeter(3);
        foreach (var cell in row.Cells.OfType<Cell>())
            cell.VerticalAlignment = VerticalAlignment.Center;

        AddLogo(row.Cells[0], appearance.LeftLogo, ParagraphAlignment.Left);
        AddLogo(row.Cells[2], appearance.RightLogo, ParagraphAlignment.Right);
        return (row.Cells[1].Elements, center.Width);

        static void AddLogo(Cell cell, byte[]? logo, ParagraphAlignment alignment)
        {
            if (logo is null)
                return;

            using var stream = new MemoryStream(logo);
            using var size = XImage.FromStream(stream);
            var scale = Math.Min(29d / size.PixelWidth, 20d / size.PixelHeight);
            var paragraph = cell.AddParagraph();
            paragraph.Format.Alignment = alignment;
            var image = paragraph.AddImage("base64:" + Convert.ToBase64String(logo));
            image.Width = Unit.FromMillimeter(size.PixelWidth * scale);
            image.Height = Unit.FromMillimeter(size.PixelHeight * scale);
        }
    }

    internal static void AddOfficials(Section section, PdfAppearance? appearance, XGraphics measure)
    {
        if (appearance is null || (string.IsNullOrWhiteSpace(appearance.ChiefJudge) && string.IsNullOrWhiteSpace(appearance.Secretary)))
            return;

        var table = section.AddTable();
        table.Rows.Alignment = RowAlignment.Center;
        table.LeftPadding = table.RightPadding = Unit.Zero;
        table.AddColumn(Unit.FromMillimeter(45));
        table.AddColumn(Unit.FromMillimeter(35));
        table.AddColumn(Unit.FromMillimeter(50));

        AddOfficial("Головний суддя", appearance.ChiefJudge);
        AddOfficial("Головний секретар", appearance.Secretary);
        table.Rows[0].KeepWith = table.Rows.Count - 1;

        void AddOfficial(string role, string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return;

            var row = table.AddRow();
            row.TopPadding = Unit.FromMillimeter(table.Rows.Count == 1 ? 10 : 4);
            foreach (var cell in row.Cells.OfType<Cell>())
                cell.VerticalAlignment = VerticalAlignment.Center;

            row.Cells[0].AddParagraph(role);
            var signature = row.Cells[1].AddParagraph("\u00a0");
            signature.Format.Borders.Bottom.Width = Unit.FromMillimeter(0.25);
            var nameParagraph = row.Cells[2].AddParagraph();
            nameParagraph.Format.LeftIndent = Unit.FromMillimeter(12);
            var nameWidth = table.Columns[2].Width.Point - nameParagraph.Format.LeftIndent.Point;
            AddWrappedText(nameParagraph, name, nameWidth, measure, new XFont(FontFamily, 10));
        }
    }

    private sealed class ReportFontResolver : IFontResolver
    {
        public FontResolverInfo? ResolveTypeface(string familyName, bool bold, bool italic) =>
            ResolveFontFace(familyName, bold) is { } faceName ? new FontResolverInfo(faceName) : null;

        public byte[] GetFont(string faceName)
        {
            using var font = OpenFont(faceName);
            using var bytes = new MemoryStream();
            font.CopyTo(bytes);
            return bytes.ToArray();
        }
    }
}
