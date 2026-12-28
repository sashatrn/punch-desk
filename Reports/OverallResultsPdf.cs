using System.Globalization;
using MigraDoc.DocumentObjectModel;
using PdfSharp.Drawing;
using PunchDesk.Data;
using static PunchDesk.Reports.ReportPdf;

namespace PunchDesk.Reports;

internal static class OverallResultsPdf
{
    private const int BodySize = 8;

    public static byte[] Create(OverallResultsReport report, PdfAppearance? appearance = null) => Render(CreateDocument(report, appearance));

    internal static byte[] CreateAwards(OverallResultsReport report, AwardsGroupOrder order, PdfAppearance? appearance = null) =>
        Render(CreateDocument(AwardsProtocol.ForOverall(report, order), appearance, awardsOnly: true));

    internal static Document CreateDocument(OverallResultsReport report, PdfAppearance? appearance = null, bool awardsOnly = false)
    {
        var status = report.Provisional ? "Попередній підсумок" : "Підсумок";
        if (awardsOnly)
            status += " · Нагородний";
        var document = ReportPdf.CreateDocument(report.Title, status);
        var section = document.Sections[0];
        section.PageSetup.Orientation = Orientation.Landscape;

        using var measure = XGraphics.CreateMeasureContext(new XSize(842, 595), XGraphicsUnit.Point, XPageDirection.Downwards);
        var (heading, headingWidth) = ProtocolHeading(section, Unit.FromMillimeter(267), appearance);
        var title = heading.AddParagraph();
        title.Format.Font.Size = Unit.FromPoint(14);
        title.Format.Font.Bold = true;
        title.Format.Alignment = ParagraphAlignment.Center;
        title.Format.KeepWithNext = true;
        title.Format.SpaceAfter = Unit.FromMillimeter(2);
        AddWrappedText(title, report.Title, headingWidth.Point, measure, new XFont(FontFamily, 14, XFontStyleEx.Bold));

        var subtitle = heading.AddParagraph($"{status} · {report.Method}");
        subtitle.Format.Alignment = ParagraphAlignment.Center;
        subtitle.Format.KeepWithNext = true;
        subtitle.Format.SpaceAfter = Unit.FromMillimeter(3);
        if (report.Simulated)
        {
            var notice = section.AddParagraph("Протокол містить тестові зчитування.");
            notice.Format.Alignment = ParagraphAlignment.Center;
            notice.Format.KeepWithNext = true;
        }

        if (report.Groups.Count == 0)
            section.AddParagraph(awardsOnly ? "У цьому заліку ще немає призерів." : "Результатів ще немає.");
        if (report.ScoringError is { } scoringError)
            section.AddParagraph($"Помилка нарахування балів · {scoringError}").Format.KeepWithNext = true;

        var rowFont = new XFont(FontFamily, BodySize);
        var headerFont = new XFont(FontFamily, BodySize, XFontStyleEx.Bold);
        foreach (var group in report.Groups)
        {
            foreach (var stageIndexes in Enumerable.Range(0, report.Stages.Count).Chunk(5))
                AddGroup(group, stageIndexes);
        }

        AddOfficials(section, appearance, measure);
        return document;

        void AddGroup(OverallResultsReport.Group group, int[] stageIndexes)
        {
            var table = section.AddTable();
            table.Rows.LeftIndent = Unit.Zero;
            table.LeftPadding = table.RightPadding = Unit.FromMillimeter(1);
            table.Borders.Width = Unit.FromMillimeter(0.3);
            table.Format.Font.Size = Unit.FromPoint(BodySize);
            var columns = new List<(string Label, double Width)>
            {
                ("Місце", 13), ("Учасник", 47), ("Клуб", 30)
            };
            var stageWidth = Math.Min(55, 135d / stageIndexes.Length);
            columns.AddRange(stageIndexes.Select(index => (report.Stages[index], stageWidth)));
            columns.Add((report.TotalLabel, 19));
            columns.Add(("Статус", 23));
            foreach (var (_, width) in columns)
                table.AddColumn(Unit.FromMillimeter(width));

            var groupRow = table.AddRow();
            groupRow.HeadingFormat = true;
            groupRow.TopPadding = Unit.FromMillimeter(3);
            var groupCell = groupRow.Cells[0];
            groupCell.MergeRight = columns.Count - 1;
            groupCell.Borders.Visible = false;
            groupRow.Format.Font.Bold = true;
            AddWrappedText(groupCell.AddParagraph(), group.Name, Unit.FromMillimeter(columns.Sum(column => column.Width) - 2).Point,
                measure, headerFont);

            var header = table.AddRow();
            header.HeadingFormat = true;
            header.Format.Font.Bold = true;
            header.Shading.Color = new Color(230, 239, 243);
            for (var index = 0; index < columns.Count; index++)
                AddWrappedText(header.Cells[index].AddParagraph(), columns[index].Label, TextWidth(index), measure, headerFont);

            foreach (var result in group.Rows)
            {
                var row = table.AddRow();
                row.TopPadding = row.BottomPadding = Unit.FromMillimeter(0.5);
                string?[] values =
                [
                    result.Place?.ToString(CultureInfo.InvariantCulture), result.Name, result.Club,
                    ..stageIndexes.Select(index => FormatCell(result.StageResults[index])),
                    result.Total, result.Status
                ];
                for (var index = 0; index < values.Length; index++)
                    AddWrappedText(row.Cells[index].AddParagraph(), string.IsNullOrEmpty(values[index]) ? "—" : values[index]!,
                        TextWidth(index), measure, rowFont);
            }

            double TextWidth(int index) => table.Columns[index].Width.Point - table.LeftPadding.Point - table.RightPadding.Point;
        }
    }

    private static string FormatCell(OverallResultsReport.Cell cell) =>
        cell.Status is null ? cell.Value ?? "—" : cell.Value is null ? cell.Status : $"{cell.Value} · {cell.Status}";
}
