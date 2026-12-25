using System.Globalization;
using MigraDoc.DocumentObjectModel;
using PdfSharp.Drawing;
using PunchDesk.Data;
using static PunchDesk.Reports.ReportPdf;

namespace PunchDesk.Reports;

internal static class RelayStartPdf
{
    internal static byte[] Create(RelaySnapshot snapshot, IReadOnlyDictionary<long, string?> chips, PdfAppearance? appearance = null) =>
        Render(CreateDocument(snapshot, chips, appearance));

    internal static Document CreateDocument(RelaySnapshot snapshot, IReadOnlyDictionary<long, string?> chips, PdfAppearance? appearance = null)
    {
        const string subtitle = "Стартовий протокол естафети";
        var document = ReportPdf.CreateDocument(snapshot.Competition.DisplayName, subtitle);
        var section = document.Sections[0];
        using var measure = XGraphics.CreateMeasureContext(new XSize(595, 842), XGraphicsUnit.Point, XPageDirection.Downwards);
        var (heading, headingWidth) = ProtocolHeading(section, ContentWidth, appearance);
        var title = heading.AddParagraph();
        title.Format.Font.Size = Unit.FromPoint(14);
        title.Format.Font.Bold = true;
        title.Format.Alignment = ParagraphAlignment.Center;
        title.Format.KeepWithNext = true;
        AddWrappedText(title, snapshot.Competition.DisplayName, headingWidth.Point, measure, new XFont(FontFamily, 14, XFontStyleEx.Bold));
        var description = heading.AddParagraph(subtitle);
        description.Format.Alignment = ParagraphAlignment.Center;
        description.Format.Font.Bold = true;
        description.Format.KeepWithNext = true;
        var date = heading.AddParagraph(snapshot.Competition.DisplayDate);
        date.Format.Alignment = ParagraphAlignment.Center;
        date.Format.KeepWithNext = true;
        var rowFont = new XFont(FontFamily, 9);
        var teamsByGroup = snapshot.Teams.ToLookup(result => result.Team.GroupId);
        foreach (var group in snapshot.Groups)
        {
            var teams = teamsByGroup[group.Id].OrderBy(team => team.Team.Number).ToArray();
            if (teams.Length == 0)
                continue;

            var start = group.Start is null ? "Старт не задано" : $"Старт {group.StartLabel}";
            var table = section.AddTable();
            table.Rows.LeftIndent = Unit.Zero;
            table.Format.Font.Size = Unit.FromPoint(9);
            table.LeftPadding = table.RightPadding = Unit.FromMillimeter(1);
            table.Borders.Width = Unit.FromMillimeter(0.2);
            string[] labels = ["№", "Команда", "Етап", "Дистанція", "Чип", "Учасник"];
            int[] widths = [12, 34, 13, 36, 22, 63];
            foreach (var width in widths)
                table.AddColumn(Unit.FromMillimeter(width));
            var groupRow = table.AddRow();
            groupRow.HeadingFormat = true;
            groupRow.TopPadding = Unit.FromMillimeter(4);
            var groupCell = groupRow.Cells[0];
            groupCell.MergeRight = labels.Length - 1;
            groupCell.Borders.Visible = false;
            var groupTitle = groupCell.AddParagraph();
            groupTitle.Format.Font.Bold = true;
            groupTitle.Format.Font.Size = Unit.FromPoint(10);
            AddWrappedText(groupTitle, $"{group.Name} · {start}", ContentWidth.Point - 2 * table.LeftPadding.Point,
                measure, new XFont(FontFamily, 10, XFontStyleEx.Bold));
            var labelRow = table.AddRow();
            labelRow.HeadingFormat = true;
            labelRow.Format.Font.Bold = true;
            labelRow.Shading.Color = new Color(238, 238, 238);
            for (var index = 0; index < labels.Length; index++)
                labelRow.Cells[index].AddParagraph(labels[index]);

            foreach (var team in teams)
                foreach (var leg in team.Legs)
                {
                    var row = table.AddRow();
                    row.TopPadding = row.BottomPadding = Unit.FromMillimeter(0.6);
                    string?[] values = [team.Team.Number.ToString(CultureInfo.InvariantCulture), team.Team.Name,
                        leg.Number.ToString(CultureInfo.InvariantCulture), leg.Course?.Name,
                        leg.Member is { } member ? chips.GetValueOrDefault(member.ParticipantId) : null, leg.Member?.Name];
                    for (var index = 0; index < values.Length; index++)
                        AddWrappedText(row.Cells[index].AddParagraph(), string.IsNullOrWhiteSpace(values[index]) ? "—" : values[index]!,
                            table.Columns[index].Width.Point - 2 * table.LeftPadding.Point, measure, rowFont);
                }
        }
        AddOfficials(section, appearance, measure);
        return document;
    }
}
