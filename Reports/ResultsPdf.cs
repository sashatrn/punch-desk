using System.Globalization;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using PdfSharp.Drawing;
using PunchDesk.Data;
using static PunchDesk.Reports.ReportPdf;

namespace PunchDesk.Reports;

internal static class ResultsPdf
{
    private const string EmptyCell = "-";
    private const int BodySize = 8;
    private const int MembersPerRow = 12;

    public static byte[] Create(StageResultsReport report, PdfAppearance? appearance = null) => Render(CreateDocument(report, appearance));

    internal static byte[] CreateAwards(StageResultsReport report, AwardsGroupOrder order, PdfAppearance? appearance = null) =>
        Render(CreateDocument(AwardsProtocol.ForStage(report, order), appearance, awardsOnly: true));

    // A4 layout from iof-reports src/templates/individual-pdf.njk and base-pdf.njk.
    // See LiveResults/Browser/iof-reports.LICENSE.
    internal static Document CreateDocument(StageResultsReport report, PdfAppearance? appearance = null, bool awardsOnly = false)
    {
        var subtitleText = report.IsRelay ? "Результати естафети"
            : report.IsTeamRogaine ? "Результати командного рогейну" : "Індивідуальні результати";
        if (awardsOnly)
            subtitleText += " · Нагородний";
        var document = ReportPdf.CreateDocument(report.Title, subtitleText);
        var section = document.Sections[0];

        using var measure = XGraphics.CreateMeasureContext(new XSize(595, 842), XGraphicsUnit.Point, XPageDirection.Downwards);
        var (heading, headingWidth) = ProtocolHeading(section, ContentWidth, appearance);
        var title = heading.AddParagraph();
        title.Format.Font.Size = Unit.FromPoint(14);
        title.Format.Font.Bold = true;
        title.Format.Alignment = ParagraphAlignment.Center;
        title.Format.KeepWithNext = true;
        title.Format.SpaceAfter = Unit.FromMillimeter(2);
        AddWrappedText(title, report.Title, headingWidth.Point, measure, new XFont(FontFamily, 14, XFontStyleEx.Bold));

        var subtitle = heading.AddParagraph(subtitleText);
        subtitle.Format.Font.Size = Unit.FromPoint(12);
        subtitle.Format.Font.Bold = true;
        subtitle.Format.Alignment = ParagraphAlignment.Center;
        subtitle.Format.KeepWithNext = true;

        var date = heading.AddParagraph(report.Date);
        date.Format.Alignment = ParagraphAlignment.Center;
        date.Format.SpaceBefore = Unit.FromMillimeter(2);
        date.Format.KeepWithNext = true;

        if (report.RogaineRules is { } rogaineRules)
        {
            var rules = section.AddParagraph(rogaineRules);
            rules.Format.Alignment = ParagraphAlignment.Center;
            rules.Format.KeepWithNext = true;
        }

        if (report.Simulated)
        {
            var notice = section.AddParagraph("Протокол містить тестові зчитування.");
            notice.Format.Alignment = ParagraphAlignment.Center;
            notice.Format.KeepWithNext = true;
        }

        if (report.ScoringError is { } scoringError)
            section.AddParagraph($"Помилка нарахування балів · {scoringError}").Format.KeepWithNext = true;

        if (report.Groups.Count == 0 && (!awardsOnly || !report.ShowTeamResults))
        {
            var empty = section.AddParagraph(awardsOnly ? "У цьому заліку ще немає призерів." : "Результатів ще немає.");
            empty.Format.SpaceBefore = Unit.FromMillimeter(5);
        }

        var rowFont = new XFont(FontFamily, BodySize);
        var headingFont = new XFont(FontFamily, 11, XFontStyleEx.Bold);
        foreach (var group in report.Groups)
            AddGroup(section, group, report, measure, rowFont, headingFont);
        if (report.ShowTeamResults)
            AddTeamStandings(section, report.TeamGroups, measure, rowFont);

        AddOfficials(section, appearance, measure);
        return document;
    }

    private static void AddTeamStandings(Section section, IReadOnlyList<TeamResultGroup> groups, XGraphics measure, XFont rowFont)
    {
        var title = section.AddParagraph("Командний залік");
        title.Format.SpaceBefore = Unit.FromMillimeter(5);
        title.Format.SpaceAfter = Unit.FromMillimeter(1);
        title.Format.Font.Size = Unit.FromPoint(12);
        title.Format.Font.Bold = true;
        title.Format.KeepWithNext = true;
        if (groups.Count == 0)
            section.AddParagraph("Командних результатів ще немає.");

        foreach (var group in groups)
        {
            var heading = section.AddParagraph(group.Name);
            heading.Format.SpaceBefore = Unit.FromMillimeter(3);
            heading.Format.SpaceAfter = Unit.FromMillimeter(1);
            heading.Format.Font.Bold = true;
            heading.Format.KeepWithNext = true;

            var table = section.AddTable();
            table.Rows.LeftIndent = Unit.Zero;
            table.LeftPadding = table.RightPadding = Unit.FromMillimeter(1);
            table.Borders.Width = Unit.FromMillimeter(0.3);
            table.Format.Font.Size = Unit.FromPoint(BodySize);
            table.AddColumn(Unit.FromMillimeter(16)).Format.Alignment = ParagraphAlignment.Center;
            var nameColumn = table.AddColumn(Unit.FromMillimeter(144));
            table.AddColumn(Unit.FromMillimeter(20)).Format.Alignment = ParagraphAlignment.Center;

            var labels = table.AddRow();
            labels.HeadingFormat = true;
            labels.Format.Font.Bold = true;
            labels.Shading.Color = new Color(238, 238, 238);
            labels.Cells[0].AddParagraph("Місце");
            labels.Cells[1].AddParagraph("Команда");
            labels.Cells[2].AddParagraph("Бали");

            foreach (var result in group.Teams)
            {
                var row = table.AddRow();
                row.TopPadding = row.BottomPadding = Unit.FromMillimeter(0.5);
                row.Cells[0].AddParagraph(result.Place.ToString(CultureInfo.InvariantCulture));
                AddWrappedText(row.Cells[1].AddParagraph(), result.Name,
                    nameColumn.Width.Point - table.LeftPadding.Point - table.RightPadding.Point, measure, rowFont);
                row.Cells[2].AddParagraph(result.Points.ToString(CultureInfo.InvariantCulture));
            }
        }
    }

    private static void AddGroup(Section section, StageResultsReport.Group group, StageResultsReport report,
        XGraphics measure, XFont rowFont, XFont headingFont)
    {
        var isRogaine = report.RogaineRules is not null;
        var showPoints = report.ShowPoints;
        var isTeam = report.IsTeamRogaine || report.IsRelay;
        var table = section.AddTable();
        table.Rows.LeftIndent = Unit.Zero;
        table.LeftPadding = table.RightPadding = Unit.FromMillimeter(1);
        table.Borders.Width = Unit.FromMillimeter(0.3);
        table.Format.Font.Size = Unit.FromPoint(BodySize);
        var headers = new List<string>(8);

        AddColumn("Місце", 12, ParagraphAlignment.Center);
        AddColumn(isTeam ? "Команда" : "Учасник", report.IsRelay ? 35 : isTeam ? 30 : isRogaine ? 40 : showPoints ? 42 : 48);
        AddColumn(report.IsRelay ? "Склад і етапи" : isTeam ? "Склад" : "Клуб",
            report.IsRelay ? 77 : isTeam ? 44 : isRogaine ? 24 : showPoints ? 35 : 40);
        AddColumn("Час", isTeam ? 18 : 21, ParagraphAlignment.Right);
        if (isRogaine)
        {
            AddColumn("Бали за КП", 16, ParagraphAlignment.Center);
            AddColumn("Штраф", 14, ParagraphAlignment.Center);
            AddColumn("Підсумок", 16, ParagraphAlignment.Center);
        }
        else if (!report.IsRelay)
        {
            AddColumn("Відст.", 22, ParagraphAlignment.Right);
            if (showPoints)
                AddColumn("Бали", 11, ParagraphAlignment.Center);
        }
        AddColumn("Статус", report.IsRelay ? 38 : isTeam ? 30 : 37);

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
        var groupTitle = group.TimeLimit is { } limit ? $"{group.Name} · Ліміт {limit} год" : group.Name;
        AddWrappedText(heading, groupTitle, ContentWidth.Point - 2 * table.LeftPadding.Point, measure, headingFont);

        var labels = table.AddRow();
        labels.HeadingFormat = true;
        labels.Shading.Color = new Color(238, 238, 238);
        labels.Format.Font.Bold = true;
        labels.TopPadding = labels.BottomPadding = Unit.FromMillimeter(0.5);
        for (var index = 0; index < headers.Count; index++)
            labels.Cells[index].AddParagraph(headers[index]);

        foreach (var result in group.Rows)
        {
            if (result.Legs is { } legs)
            {
                var row = AddResultRow([result.Place?.ToString(CultureInfo.InvariantCulture), result.Name, result.Progress, result.Time, result.Status]);
                row.Format.Font.Bold = true;
                row.KeepWith = legs.Count > 0 ? 1 : 0;
                foreach (var leg in legs)
                    AddResultRow([" ", $"Етап {leg.Number}", $"{leg.Name ?? "—"} · {leg.Course ?? "—"}", leg.Time,
                        $"{leg.Status} · Разом {leg.Total ?? "—"}"], "—");
                continue;
            }
            var rosterParts = result.Members?.Chunk(MembersPerRow).ToArray() ?? [];
            var values = new List<string?>
            {
                result.Place?.ToString(CultureInfo.InvariantCulture), result.Name,
                isTeam ? string.Join(", ", rosterParts.FirstOrDefault() ?? []) : result.Club, result.Time
            };
            if (isRogaine)
            {
                values.Add(result.Collected?.ToString(CultureInfo.InvariantCulture));
                values.Add(result.Penalty?.ToString(CultureInfo.InvariantCulture));
                values.Add(result.Net?.ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                values.Add(result.Behind);
                if (showPoints)
                    values.Add(result.Points?.ToString(CultureInfo.InvariantCulture));
            }
            values.Add(result.Status);
            AddResultRow(values);

            // A MigraDoc table row cannot split across pages.
            foreach (var members in rosterParts.Skip(1))
                AddResultRow(["", $"{result.Name} (продовження)", string.Join(", ", members), "", "", "", "", ""], "");
        }

        Row AddResultRow(IReadOnlyList<string?> values, string emptyText = EmptyCell)
        {
            var row = table.AddRow();
            row.TopPadding = row.BottomPadding = Unit.FromMillimeter(0.5);
            for (var index = 0; index < values.Count; index++)
            {
                var available = table.Columns[index].Width.Point - table.LeftPadding.Point - table.RightPadding.Point;
                var value = values[index];
                AddWrappedText(row.Cells[index].AddParagraph(), string.IsNullOrEmpty(value) ? emptyText : value,
                    available, measure, rowFont);
            }
            return row;
        }

        void AddColumn(string label, double width, ParagraphAlignment alignment = ParagraphAlignment.Left)
        {
            var column = table.AddColumn(Unit.FromMillimeter(width));
            column.Format.Alignment = alignment;
            headers.Add(label);
        }
    }
}
