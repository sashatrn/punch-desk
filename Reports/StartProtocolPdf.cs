using System.Globalization;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using PdfSharp.Drawing;
using PunchDesk.Data;
using SkiaSharp;
using static PunchDesk.Reports.ReportPdf;

namespace PunchDesk.Reports;

internal enum StartProtocolFormat { Minute, Group, Club }

internal static class StartProtocolPdf
{
    private const int BodySize = 9;
    private const int MaxRowsPerMinuteBlock = 25;
    private static readonly CultureInfo Ukrainian = CultureInfo.GetCultureInfo("uk-UA");
    private static readonly StringComparer Names = StringComparer.Create(Ukrainian, ignoreCase: true);
    private static readonly Lazy<string> StartMarkImage = new(CreateStartMarkImage);

    internal static string Label(StartProtocolFormat format) => format switch
    {
        StartProtocolFormat.Minute => "Хвилинний",
        StartProtocolFormat.Group => "По групах",
        StartProtocolFormat.Club => "По клубах",
        _ => throw new ArgumentOutOfRangeException(nameof(format))
    };

    internal static byte[] Create(Competition competition, StartProtocol protocol, StartProtocolFormat format, PdfAppearance? appearance = null) =>
        Render(CreateDocument(competition, protocol, format, appearance));

    internal static Document CreateDocument(Competition competition, StartProtocol protocol, StartProtocolFormat format,
        PdfAppearance? appearance = null)
    {
        var document = ReportPdf.CreateDocument(competition.DisplayName, $"Стартовий протокол - {Label(format).ToLower(Ukrainian)}");
        var section = document.Sections[0];
        using var measure = XGraphics.CreateMeasureContext(new XSize(595, 842), XGraphicsUnit.Point, XPageDirection.Downwards);
        var showStartNumbers = !competition.IsTeamRogaine && protocol.Entries.Any(entry => entry.StartNumber.HasValue);
        var layout = new Layout(section, format, measure, competition, document.Info.Subject, showStartNumbers, appearance);
        var headingElements = section.Elements.Count;
        if (protocol.Entries.Count == 0)
        {
            section.AddParagraph("Учасників ще немає.");
            AddOfficials(section, appearance, measure);
            return document;
        }

        switch (format)
        {
            case StartProtocolFormat.Minute:
                layout.AddTable(null, null, Sort(protocol.Entries));
                break;
            case StartProtocolFormat.Group:
                foreach (var group in protocol.Entries.GroupBy(entry => entry.GroupId).OrderBy(group => group.First().Group, Names))
                {
                    var ordered = Sort(group);
                    var scheduled = ordered.Where(entry => entry.Time.HasValue).ToArray();
                    var course = Course.FormatDisplayName(ordered[0].CourseName, ordered[0].CourseLengthMeters);
                    var details = $"{course} · Учасників: {ordered.Length}";
                    details += scheduled.Length > 0
                        ? $" · Перший старт: {scheduled[0].TimeLabel} · Останній старт: {scheduled[^1].TimeLabel}"
                        : " · Перший старт: - · Останній старт: -";
                    layout.AddTable(ordered[0].Group, details, ordered);
                }
                break;
            case StartProtocolFormat.Club:
                foreach (var club in protocol.Entries.GroupBy(entry => entry.Club.Trim(), Names)
                    .OrderBy(group => group.Key.Length == 0).ThenBy(group => group.Key, Names))
                    layout.AddTable(club.Key.Length == 0 ? "Без клубу" : club.Key, null, Sort(club));
                KeepClubsTogether(section, headingElements);
                break;
        }

        AddOfficials(section, appearance, measure);
        return document;
    }

    private static void KeepClubsTogether(Section source, int headingElements)
    {
        var clubs = source.Elements.Skip(headingElements).OfType<Table>().ToArray();
        // Use the actual title on page one. Other clubs can move to a fresh page.
        var measurement = ReportPdf.CreateDocument("", "");
        var section = measurement.Sections[0];
        foreach (var heading in source.Elements.Take(headingElements))
            section.Elements.Add((DocumentObject)heading.Clone());
        for (var index = 0; index < clubs.Length; index++)
        {
            if (index > 0)
                section.AddPageBreak();
            var copy = clubs[index].Clone();
            copy.Tag = index;
            section.Add(copy);
        }

        var renderer = new DocumentRenderer(measurement);
        renderer.PrepareDocument();
        var pageCounts = new int[clubs.Length];
        var pageCount = renderer.FormattedDocument!.PageCount;
        for (var page = 1; page <= pageCount; page++)
        {
            foreach (var index in renderer.GetDocumentObjectsFromPage(page).OfType<Table>().Select(table => table.Tag).OfType<int>().Distinct())
                pageCounts[index]++;
        }
        for (var index = 0; index < clubs.Length; index++)
        {
            // The first two rows are repeated headings. Keep the body of a one-page club together.
            if (pageCounts[index] == 1)
                clubs[index].Rows[2].KeepWith = clubs[index].Rows.Count - 3;
        }
    }

    private static StartProtocolEntry[] Sort(IEnumerable<StartProtocolEntry> entries) => entries
        .OrderBy(entry => !entry.Time.HasValue).ThenBy(entry => entry.Time)
        .ThenBy(entry => entry.Participant, Names).ThenBy(entry => entry.Group, Names)
        .ThenBy(entry => entry.ParticipantId).ToArray();

    private static string CreateStartMarkImage()
    {
        // The bundled report font has no checkmark glyph.
        using var surface = SKSurface.Create(new SKImageInfo(64, 64));
        surface.Canvas.Clear(SKColors.Transparent);
        using var path = new SKPath();
        path.MoveTo(9, 34);
        path.LineTo(25, 50);
        path.LineTo(56, 13);
        using var ink = new SKPaint
        {
            Color = SKColors.Black, IsAntialias = true, Style = SKPaintStyle.Stroke,
            StrokeWidth = 7, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round
        };
        surface.Canvas.DrawPath(path, ink);
        using var image = surface.Snapshot();
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        return "base64:" + Convert.ToBase64String(png.ToArray());
    }

    private sealed class Layout
    {
        private readonly Section _section;
        private readonly StartProtocolFormat _format;
        private readonly bool _showStartNumbers;
        private readonly XGraphics _measure;
        private readonly XFont _body = new(FontFamily, BodySize);
        private readonly XFont _heading = new(FontFamily, 11, XFontStyleEx.Bold);

        internal Layout(Section section, StartProtocolFormat format, XGraphics measure, Competition competition, string subtitle,
            bool showStartNumbers, PdfAppearance? appearance)
        {
            _section = section;
            _format = format;
            _showStartNumbers = showStartNumbers;
            _measure = measure;
            var (heading, headingWidth) = ProtocolHeading(section, ContentWidth, appearance);
            var title = heading.AddParagraph();
            title.Format.Font.Size = Unit.FromPoint(14);
            title.Format.Font.Bold = true;
            title.Format.Alignment = ParagraphAlignment.Center;
            title.Format.KeepWithNext = true;
            title.Format.SpaceAfter = Unit.FromMillimeter(2);
            AddWrappedText(title, competition.DisplayName, headingWidth.Point, measure, new XFont(FontFamily, 14, XFontStyleEx.Bold));

            var type = heading.AddParagraph(subtitle);
            type.Format.Alignment = ParagraphAlignment.Center;
            type.Format.Font.Bold = true;
            type.Format.KeepWithNext = true;
            var date = heading.AddParagraph(competition.Date.ToString("dd.MM.yyyy", Ukrainian));
            date.Format.Alignment = ParagraphAlignment.Center;
            date.Format.KeepWithNext = true;
            date.Format.SpaceAfter = Unit.FromMillimeter(3);
        }

        internal void AddTable(string? heading, string? details, IReadOnlyList<StartProtocolEntry> entries)
        {
            var table = _section.AddTable();
            table.Rows.LeftIndent = Unit.Zero;
            table.LeftPadding = table.RightPadding = Unit.FromMillimeter(2);
            table.Format.Font.Size = Unit.FromPoint(BodySize);
            table.Borders.Color = new Color(210, 217, 216);
            table.Borders.Width = Unit.FromPoint(0.4);

            var showSeconds = _format == StartProtocolFormat.Minute && entries.Any(entry => entry.Time is { Second: > 0 });
            (string Label, int Width, Func<StartProtocolEntry, string> Text) startMark = ("", 8, static _ => "");
            (string Label, int Width, Func<StartProtocolEntry, string> Text)[] columns = _format switch
            {
                StartProtocolFormat.Group => [("Час старту", 26, Time), ("Чип", 22, Chip), ("Учасник", 77, Name), ("Клуб", 55, Club)],
                StartProtocolFormat.Club => [("Час старту", 26, Time), ("Чип", 22, Chip), ("Учасник", 92, Name), ("Група", 40, Group)],
                _ when showSeconds => [("Хвилина", 21, Minute), ("с", 10, Seconds), startMark, ("Чип", 22, Chip),
                    ("Учасник", 56, Name), ("Група", 28, Group), ("Клуб", 35, Club)],
                _ => [("Хвилина", 21, Minute), startMark, ("Чип", 22, Chip), ("Учасник", 66, Name), ("Група", 28, Group), ("Клуб", 35, Club)]
            };
            if (_showStartNumbers)
            {
                const int numberWidth = 23;
                var participantIndex = Array.FindIndex(columns, column => column.Label == "Учасник");
                var participant = columns[participantIndex];
                columns = [..columns[..participantIndex], ("№", numberWidth, Number),
                    (participant.Label, participant.Width - numberWidth, participant.Text), ..columns[(participantIndex + 1)..]];
            }
            foreach (var column in columns)
                table.AddColumn(Unit.FromMillimeter(column.Width));

            if (heading is not null)
                AddSectionRow(heading, details, repeat: true);
            var labels = table.AddRow();
            labels.HeadingFormat = true;
            labels.Format.Font.Bold = true;
            labels.Shading.Color = new Color(224, 236, 230);
            labels.TopPadding = labels.BottomPadding = Unit.FromMillimeter(1);
            for (var index = 0; index < columns.Length; index++)
            {
                var cell = labels.Cells[index];
                var label = cell.AddParagraph(columns[index].Label);
                if (columns[index].Label.Length == 0)
                {
                    cell.VerticalAlignment = VerticalAlignment.Center;
                    label.Format.Alignment = ParagraphAlignment.Center;
                    var mark = label.AddImage(StartMarkImage.Value);
                    mark.Width = Unit.FromMillimeter(2.7);
                }
            }

            var scheduled = entries.Where(entry => entry.Time.HasValue);
            if (_format == StartProtocolFormat.Minute)
            {
                var shade = true;
                foreach (var minute in scheduled.GroupBy(entry => entry.Time!.Value.Hour * 60 + entry.Time.Value.Minute))
                {
                    // Repeat the minute for an unusually large block so the table can still paginate.
                    foreach (var block in minute.Chunk(MaxRowsPerMinuteBlock))
                    {
                        var first = AddEntry(block[0], shade);
                        first.KeepWith = block.Length - 1;
                        first.Borders.Top.Width = Unit.FromPoint(0.7);
                        first.Borders.Top.Color = new Color(156, 174, 169);
                        first.Cells[0].MergeDown = block.Length - 1;
                        first.Cells[0].VerticalAlignment = VerticalAlignment.Center;
                        first.Cells[0].Format.Font.Bold = true;
                        foreach (var entry in block.Skip(1))
                            AddEntry(entry, shade, skipMinute: true);
                    }
                    shade = !shade;
                }
            }
            else
            {
                foreach (var entry in scheduled)
                    AddEntry(entry);
            }

            var unassigned = entries.Where(entry => !entry.Time.HasValue).ToArray();
            if (unassigned.Length > 0)
            {
                AddSectionRow("Без стартового часу", null, repeat: false);
                foreach (var entry in unassigned)
                    AddEntry(entry);
            }

            Row AddEntry(StartProtocolEntry entry, bool shade = false, bool skipMinute = false)
            {
                var row = table.AddRow();
                row.TopPadding = row.BottomPadding = Unit.FromMillimeter(0.7);
                if (shade)
                    row.Shading.Color = new Color(245, 249, 247);
                for (var index = skipMinute ? 1 : 0; index < columns.Length; index++)
                {
                    var width = table.Columns[index].Width.Point - table.LeftPadding.Point - table.RightPadding.Point;
                    AddWrappedText(row.Cells[index].AddParagraph(), columns[index].Text(entry), width, _measure, _body);
                }
                return row;
            }

            void AddSectionRow(string name, string? subtitle, bool repeat)
            {
                var row = table.AddRow();
                row.HeadingFormat = repeat;
                row.KeepWith = repeat ? 0 : 1;
                row.TopPadding = Unit.FromMillimeter(2.5);
                row.BottomPadding = Unit.FromMillimeter(1);
                row.Cells[0].MergeRight = columns.Length - 1;
                row.Cells[0].Borders.Visible = false;
                var width = ContentWidth.Point - table.LeftPadding.Point - table.RightPadding.Point;
                var paragraph = row.Cells[0].AddParagraph();
                paragraph.Format.Font.Size = Unit.FromPoint(11);
                paragraph.Format.Font.Bold = true;
                AddWrappedText(paragraph, name, width, _measure, _heading);
                if (subtitle is not null)
                    AddWrappedText(row.Cells[0].AddParagraph(), subtitle, width, _measure, _body);
            }
        }

        private static string Time(StartProtocolEntry entry) => entry.EditableTimeLabel ?? "-";
        private static string Minute(StartProtocolEntry entry) => entry.Time?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "-";
        private static string Seconds(StartProtocolEntry entry) => entry.Time?.Second.ToString("00", CultureInfo.InvariantCulture) ?? "";
        private static string Chip(StartProtocolEntry entry) => entry.Chip?.ToString(CultureInfo.InvariantCulture) ?? "-";
        private static string Number(StartProtocolEntry entry) => entry.StartNumber?.ToString(CultureInfo.InvariantCulture) ?? "";
        private static string Name(StartProtocolEntry entry) => entry.Participant;
        private static string Group(StartProtocolEntry entry) => entry.Group;
        private static string Club(StartProtocolEntry entry) => string.IsNullOrWhiteSpace(entry.Club) ? "-" : entry.Club.Trim();
    }
}
