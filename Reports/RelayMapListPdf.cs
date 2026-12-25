using System.Globalization;
using MigraDoc.DocumentObjectModel;
using PdfSharp.Drawing;
using PunchDesk.Data;
using static PunchDesk.Reports.ReportPdf;

namespace PunchDesk.Reports;

internal static class RelayMapListPdf
{
    internal static byte[] Create(Competition competition, IReadOnlyList<RelayGroup> groups,
        IReadOnlyList<RelayCourseReservation> assignments, IReadOnlyList<Course> courses, PdfAppearance? appearance = null)
    {
        const string subtitle = "Відомість видачі карт";
        var document = ReportPdf.CreateDocument(competition.DisplayName, subtitle);
        var section = document.Sections[0];
        using var measure = XGraphics.CreateMeasureContext(new XSize(595, 842), XGraphicsUnit.Point, XPageDirection.Downwards);
        var (heading, width) = ProtocolHeading(section, ContentWidth, appearance);
        var bold = new XFont(FontFamily, 10, XFontStyleEx.Bold);
        var font = new XFont(FontFamily, 9);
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
            table.AddColumn(Unit.FromMillimeter(18));
            table.AddColumn(Unit.FromMillimeter(18));
            var courseColumn = table.AddColumn(Unit.FromMillimeter(144));

            var groupHeading = table.AddRow();
            groupHeading.HeadingFormat = true;
            groupHeading.TopPadding = Unit.FromMillimeter(3);
            var groupCell = groupHeading.Cells[0];
            groupCell.MergeRight = 2;
            groupCell.Borders.Visible = false;
            var name = groupCell.AddParagraph();
            name.Format.Font.Bold = true;
            AddWrappedText(name, group.Name, ContentWidth.Point - 2 * table.LeftPadding.Point, measure, bold);

            var labels = table.AddRow();
            labels.HeadingFormat = true;
            labels.Format.Font.Bold = true;
            labels.Shading.Color = new Color(238, 238, 238);
            labels.Cells[0].AddParagraph("№ команди");
            labels.Cells[1].AddParagraph("Етап");
            labels.Cells[2].AddParagraph("Дистанція на карті");
            foreach (var assignment in byGroup[group.Id].OrderBy(item => item.Bib))
                for (var index = 0; index < assignment.CourseIds.Count; index++)
                {
                    var row = table.AddRow();
                    row.Cells[0].AddParagraph(assignment.Bib.ToString(CultureInfo.InvariantCulture));
                    row.Cells[1].AddParagraph((index + 1).ToString(CultureInfo.InvariantCulture));
                    AddWrappedText(row.Cells[2].AddParagraph(), courseNames[assignment.CourseIds[index]],
                        courseColumn.Width.Point - 2 * table.LeftPadding.Point, measure, font);
                }
        }
        AddOfficials(section, appearance, measure);
        return Render(document);
    }
}
