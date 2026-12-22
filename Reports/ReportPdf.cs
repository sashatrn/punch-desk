using System.Globalization;
using System.Text.RegularExpressions;
using MigraDoc.DocumentObjectModel;
using MigraDoc.Rendering;
using PdfSharp.Drawing;
using PdfSharp.Fonts;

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
        using var output = new MemoryStream();
        pdf.Save(output, closeStream: false);
        return output.ToArray();
    }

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

    private sealed class ReportFontResolver : IFontResolver
    {
        public FontResolverInfo? ResolveTypeface(string familyName, bool bold, bool italic) =>
            familyName.Equals(FontFamily, StringComparison.OrdinalIgnoreCase)
                ? new FontResolverInfo(bold ? "LiberationSans-Bold" : "LiberationSans-Regular")
                : null;

        public byte[] GetFont(string faceName)
        {
            using var font = typeof(ReportPdf).Assembly.GetManifestResourceStream($"PunchDesk.Reports.Fonts.{faceName}.ttf")
                ?? throw new InvalidOperationException($"Не вдалося завантажити шрифт для PDF ({faceName}).");
            using var bytes = new MemoryStream();
            font.CopyTo(bytes);
            return bytes.ToArray();
        }
    }
}
