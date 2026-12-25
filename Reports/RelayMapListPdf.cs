using System.Globalization;
using MigraDoc.DocumentObjectModel;
using PdfSharp.Drawing;
using PunchDesk.Data;
using static PunchDesk.Reports.ReportPdf;

namespace PunchDesk.Reports;

internal static class RelayMapListPdf
{
    internal static byte[] Create(Competition competition, IReadOnlyList<RelayGroup> groups,
        IReadOnlyList<RelayCourseReservation> assignments, IReadOnlyList<Course> courses, PdfAppearance? appearance = null) =>
        Render(CreateDocument(competition, groups, assignments, courses, appearance));

    internal static Document CreateDocument(Competition competition, IReadOnlyList<RelayGroup> groups,
        IReadOnlyList<RelayCourseReservation> assignments, IReadOnlyList<Course> courses, PdfAppearance? appearance = null)
    {
        const string subtitle = "Відомість видачі карт";
        var document = ReportPdf.CreateDocument(competition.DisplayName, subtitle);
        var section = document.Sections[0];
        var landscape = assignments.Any(assignment => assignment.CourseIds.Count > 6);
        var contentWidth = landscape ? Unit.FromMillimeter(267) : ContentWidth;
        if (landscape)
            section.PageSetup.Orientation = Orientation.Landscape;
        using var measure = XGraphics.CreateMeasureContext(new XSize(595, 842), XGraphicsUnit.Point, XPageDirection.Downwards);
        var (heading, width) = ProtocolHeading(section, contentWidth, appearance);
        var bold = new XFont(FontFamily, 10, XFontStyleEx.Bold);
        var font = new XFont(FontFamily, 9);
        var headerFont = new XFont(FontFamily, 9, XFontStyleEx.Bold);
        var title = heading.AddParagraph();
        title.Format.Alignment = ParagraphAlignment.Center;
        title.Format.Font.Bold = true;
        title.Format.KeepWithNext = true;
        AddWrappedText(title, competition.DisplayName, width.Point, measure, bold);
        var caption = heading.AddParagraph($"{subtitle} · {competition.DisplayDate}");
        caption.Format.Alignment = ParagraphAlignment.Center;
        caption.Format.KeepWithNext = true;

        var byGroup = assignments.ToLookup(assignment => assignment.GroupId);
        var courseNames = courses.ToDictionary(course => course.Id, course => course.Name);
        foreach (var group in groups)
        {
            if (!byGroup.Contains(group.Id))
                continue;
            var table = section.AddTable();
            table.Rows.LeftIndent = Unit.Zero;
            table.Format.Font.Size = Unit.FromPoint(9);
            table.LeftPadding = table.RightPadding = Unit.FromMillimeter(1);
            table.Borders.Width = Unit.FromMillimeter(0.2);
            var bibColumn = table.AddColumn(Unit.FromMillimeter(24));
            var legWidth = Unit.FromPoint((contentWidth.Point - bibColumn.Width.Point) / group.LegCount);
            for (var leg = 0; leg < group.LegCount; leg++)
                table.AddColumn(legWidth);
            var legTextWidth = legWidth.Point - table.LeftPadding.Point - table.RightPadding.Point;

            var groupHeading = table.AddRow();
            groupHeading.HeadingFormat = true;
            groupHeading.TopPadding = Unit.FromMillimeter(3);
            var groupCell = groupHeading.Cells[0];
            groupCell.MergeRight = group.LegCount;
            groupCell.Borders.Visible = false;
            var name = groupCell.AddParagraph();
            name.Format.Font.Bold = true;
            AddWrappedText(name, group.Name, contentWidth.Point - 2 * table.LeftPadding.Point, measure, bold);

            var labels = table.AddRow();
            labels.HeadingFormat = true;
            labels.Format.Font.Bold = true;
            labels.Shading.Color = new Color(238, 238, 238);
            labels.Cells[0].AddParagraph("№ команди");
            for (var leg = 0; leg < group.LegCount; leg++)
                AddWrappedText(labels.Cells[leg + 1].AddParagraph(), $"Етап {leg + 1}", legTextWidth, measure, headerFont);

            foreach (var assignment in byGroup[group.Id].OrderBy(item => item.Bib))
            {
                var row = table.AddRow();
                row.Cells[0].AddParagraph(assignment.Bib.ToString(CultureInfo.InvariantCulture));
                for (var leg = 0; leg < assignment.CourseIds.Count; leg++)
                    AddWrappedText(row.Cells[leg + 1].AddParagraph(), courseNames[assignment.CourseIds[leg]], legTextWidth, measure, font);
            }
        }
        AddOfficials(section, appearance, measure);
        return document;
    }
}
