using System.Globalization;
using System.Text.RegularExpressions;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using PdfSharp.Drawing;
using PdfSharp.Fonts;

namespace PunchDesk.Reports;

internal static class ResultsPdf
{
    private const string FontFamily = "Liberation Sans";
    private const string EmptyCell = "-";
    private const int BodySize = 8;
    private static readonly Unit ContentWidth = Unit.FromMillimeter(180);

    static ResultsPdf()
    {
        GlobalFontSettings.FontResolver = new ReportFontResolver();
        MigraDoc.PredefinedFontsAndChars.ErrorFontName = FontFamily;
    }

    public static byte[] Create(IndividualResultsReport report)
    {
        var renderer = new PdfDocumentRenderer { Document = CreateDocument(report) };
        renderer.RenderDocument();
        using var pdf = renderer.PdfDocument;
        using var output = new MemoryStream();
        pdf.Save(output, closeStream: false);
        return output.ToArray();
    }

    // A4 layout from iof-reports src/templates/individual-pdf.njk and base-pdf.njk.
    // See LiveResults/Browser/iof-reports.LICENSE.
    internal static Document CreateDocument(IndividualResultsReport report)
    {
        var document = new Document();
        document.Info.Title = report.Title;
        document.Info.Subject = "Індивідуальні результати";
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

        using var measure = XGraphics.CreateMeasureContext(new XSize(595, 842), XGraphicsUnit.Point, XPageDirection.Downwards);
        var title = section.AddParagraph();
        title.Format.Font.Size = Unit.FromPoint(14);
        title.Format.Font.Bold = true;
        title.Format.Alignment = ParagraphAlignment.Center;
        title.Format.KeepWithNext = true;
        title.Format.SpaceAfter = Unit.FromMillimeter(2);
        AddWrappedText(title, report.Title, ContentWidth.Point, measure, new XFont(FontFamily, 14, XFontStyleEx.Bold));

        var subtitle = section.AddParagraph("Індивідуальні результати");
        subtitle.Format.Font.Size = Unit.FromPoint(12);
        subtitle.Format.Font.Bold = true;
        subtitle.Format.Alignment = ParagraphAlignment.Center;
        subtitle.Format.KeepWithNext = true;

        var date = section.AddParagraph(report.Date);
        date.Format.Alignment = ParagraphAlignment.Center;
        date.Format.SpaceBefore = Unit.FromMillimeter(2);
        date.Format.KeepWithNext = true;

        if (report.Simulated)
        {
            var notice = section.AddParagraph("Протокол містить тестові зчитування.");
            notice.Format.Alignment = ParagraphAlignment.Center;
            notice.Format.KeepWithNext = true;
        }

        var footer = section.Footers.Primary.AddParagraph("Сторінка ");
        footer.Format.Font.Size = Unit.FromPoint(9);
        footer.Format.Alignment = ParagraphAlignment.Center;
        footer.AddPageField();
        footer.AddText(" з ");
        footer.AddNumPagesField();

        if (report.Groups.Count == 0)
        {
            var empty = section.AddParagraph("Результатів ще немає.");
            empty.Format.SpaceBefore = Unit.FromMillimeter(5);
        }

        var rowFont = new XFont(FontFamily, BodySize);
        var headingFont = new XFont(FontFamily, 11, XFontStyleEx.Bold);
        foreach (var group in report.Groups)
            AddGroup(section, group, report.ShowPoints, measure, rowFont, headingFont);

        return document;
    }

    private static void AddGroup(Section section, IndividualResultsReport.Group group, bool showPoints,
        XGraphics measure, XFont rowFont, XFont headingFont)
    {
        var table = section.AddTable();
        table.Rows.LeftIndent = Unit.Zero;
        table.LeftPadding = table.RightPadding = Unit.FromMillimeter(1);
        table.Borders.Width = Unit.FromMillimeter(0.3);
        table.Format.Font.Size = Unit.FromPoint(BodySize);
        var headers = new List<string>(7);

        AddColumn("Місце", 12, ParagraphAlignment.Center);
        AddColumn("Учасник", showPoints ? 42 : 48);
        AddColumn("Клуб", showPoints ? 35 : 40);
        AddColumn("Час", 21, ParagraphAlignment.Right);
        AddColumn("Відст.", 22, ParagraphAlignment.Right);
        if (showPoints)
            AddColumn("Бали", 11, ParagraphAlignment.Center);
        AddColumn("Статус", 37);

        var groupHeading = table.AddRow();
        groupHeading.HeadingFormat = true;
        groupHeading.TopPadding = Unit.FromMillimeter(3);
        groupHeading.BottomPadding = Unit.FromMillimeter(1);
        var groupCell = groupHeading.Cells[0];
        groupCell.MergeRight = table.Columns.Count - 1;
        groupCell.Borders.Visible = false;
        var heading = groupCell.AddParagraph();
        heading.Format.Alignment = ParagraphAlignment.Left;
        heading.Format.Font.Size = Unit.FromPoint(11);
        heading.Format.Font.Bold = true;
        AddWrappedText(heading, group.Name, ContentWidth.Point - 2 * table.LeftPadding.Point, measure, headingFont);

        var labels = table.AddRow();
        labels.HeadingFormat = true;
        labels.Shading.Color = new Color(238, 238, 238);
        labels.Format.Font.Bold = true;
        labels.TopPadding = labels.BottomPadding = Unit.FromMillimeter(0.5);
        for (var index = 0; index < headers.Count; index++)
            labels.Cells[index].AddParagraph(headers[index]);

        foreach (var result in group.Rows)
        {
            var row = table.AddRow();
            row.TopPadding = row.BottomPadding = Unit.FromMillimeter(0.5);
            var values = new List<string?>
            {
                result.Place?.ToString(CultureInfo.InvariantCulture), result.Name, result.Club, result.Time, result.Behind
            };
            if (showPoints)
                values.Add(result.Points?.ToString(CultureInfo.InvariantCulture));
            values.Add(result.Status);

            for (var index = 0; index < values.Count; index++)
            {
                var available = table.Columns[index].Width.Point - table.LeftPadding.Point - table.RightPadding.Point;
                var value = values[index];
                AddWrappedText(row.Cells[index].AddParagraph(), string.IsNullOrEmpty(value) ? EmptyCell : value,
                    available, measure, rowFont);
            }
        }

        void AddColumn(string label, double width, ParagraphAlignment alignment = ParagraphAlignment.Left)
        {
            var column = table.AddColumn(Unit.FromMillimeter(width));
            column.Format.Alignment = alignment;
            headers.Add(label);
        }
    }

    private static void AddWrappedText(Paragraph paragraph, string value, double width, XGraphics measure, XFont font)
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

    private sealed class ReportFontResolver : IFontResolver
    {
        public FontResolverInfo? ResolveTypeface(string familyName, bool bold, bool italic) =>
            familyName.Equals(FontFamily, StringComparison.OrdinalIgnoreCase)
                ? new FontResolverInfo(bold ? "LiberationSans-Bold" : "LiberationSans-Regular")
                : null;

        public byte[] GetFont(string faceName)
        {
            using var font = typeof(ResultsPdf).Assembly.GetManifestResourceStream($"PunchDesk.Reports.Fonts.{faceName}.ttf")
                ?? throw new InvalidOperationException($"Не вдалося завантажити шрифт для PDF ({faceName}).");
            using var bytes = new MemoryStream();
            font.CopyTo(bytes);
            return bytes.ToArray();
        }
    }
}
