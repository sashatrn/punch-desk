using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using PdfSharp.Pdf.IO;
using PunchDesk.Data;
using PunchDesk.Reports;
using PunchDesk.Views;
using Xunit;

namespace PunchDesk.Tests;

public sealed class StartProtocolPdfTests
{
    private static readonly Competition Competition = new(1, "Весняний старт", new DateOnly(2027, 4, 17));

    [Theory]
    [InlineData((int)StartProtocolFormat.Minute, 1, 1)]
    [InlineData((int)StartProtocolFormat.Group, 2, 2)]
    [InlineData((int)StartProtocolFormat.Club, 3, 2)]
    public void ExportIncludesAllParticipantsAndGroupsTheSavedTimes(int formatValue, int tableCount, int unassignedBlocks)
    {
        var format = (StartProtocolFormat)formatValue;
        var protocol = Protocol(
            Entry(1, 1, "Юніори", "Довга", "Коваль Ірина", "Компас", new TimeOnly(10, 2, 30)) with { Chip = 8022228 },
            Entry(2, 2, "Еліта", "Коротка", "Лисенко Ольга", "Січ", new TimeOnly(10, 0)) with { CourseLengthMeters = 4400 },
            Entry(3, 1, "Юніори", "Довга", "Коваль Марія", "", null),
            Entry(4, 2, "Еліта", "Коротка", "Дорош Андрій", "Компас", new TimeOnly(10, 2, 30)),
            Entry(5, 2, "Еліта", "Коротка", "Іваненко Іван", "Січ", null));
        var document = StartProtocolPdf.CreateDocument(Competition, protocol, format);
        var section = document.Sections[0];
        var tables = section.Elements.OfType<Table>().ToArray();
        Assert.Equal(tableCount, tables.Length);
        Assert.Equal(PageFormat.A4, section.PageSetup.PageFormat);
        var rows = tables.SelectMany(table => table.Rows.OfType<Row>()).ToArray();
        var cells = rows.SelectMany(row => row.Cells.OfType<Cell>()).Select(CellText).ToArray();
        Assert.Equal(2, cells.Count(text => text == (format == StartProtocolFormat.Minute ? "30" : "10:02:30")));
        Assert.Equal(unassignedBlocks, cells.Count(text => text == "Без стартового часу"));
        foreach (var entry in protocol.Entries)
            Assert.Single(cells, text => text == entry.Participant);
        foreach (var table in tables)
        {
            var labels = table.Rows.OfType<Row>().First(row => CellText(row.Cells[0]) is "Хвилина" or "Час старту");
            var headers = labels.Cells.OfType<Cell>().Select(CellText).ToArray();
            Assert.Equal("Учасник", headers[Array.IndexOf(headers, "Чип") + 1]);
            Assert.Equal(format == StartProtocolFormat.Minute, headers.Contains(""));
        }
        var chipRow = Assert.Single(rows, row => row.Cells.OfType<Cell>().Any(cell => CellText(cell) == "Коваль Ірина"));
        var chipCells = chipRow.Cells.OfType<Cell>().Select(CellText).ToArray();
        Assert.Equal("8022228", chipCells[Array.IndexOf(chipCells, "Коваль Ірина") - 1]);

        if (format == StartProtocolFormat.Minute)
        {
            Assert.Equal(["10:00", "10:02", "", "Без стартового часу", "-", "-"],
                rows.Skip(1).Select(row => CellText(row.Cells[0])));
        }
        else if (format == StartProtocolFormat.Group)
        {
            Assert.Equal("Еліта", ParagraphText((Paragraph)tables[0].Rows[0].Cells[0].Elements[0]));
            Assert.Contains("Коротка · 4,4 км · Учасників: 3 · Перший старт: 10:00 · Останній старт: 10:02:30", cells[0]);
            Assert.Contains(cells, text => text.Contains("Довга · Учасників: 2"));
        }
        else
        {
            Assert.Equal("Без клубу", CellText(tables[^1].Rows[0].Cells[0]));
        }
    }

    [Theory]
    [InlineData((int)StartProtocolFormat.Minute)]
    [InlineData((int)StartProtocolFormat.Group)]
    [InlineData((int)StartProtocolFormat.Club)]
    public void IndividualNumbersAppearBeforeParticipantInEveryTable(int formatValue)
    {
        var format = (StartProtocolFormat)formatValue;
        var protocol = Protocol(
            Entry(1, 1, "Юніори", "Довга", "Коваль Ірина", "Компас", new TimeOnly(10, 2, 30)) with { StartNumber = int.MaxValue },
            Entry(2, 2, "Еліта", "Коротка", "Лисенко Ольга", "Січ", new TimeOnly(10, 0)),
            Entry(3, 1, "Юніори", "Довга", "Коваль Марія", "Компас", null) with { StartNumber = 51 });
        var document = StartProtocolPdf.CreateDocument(Competition, protocol, format);
        var tables = document.Sections[0].Elements.OfType<Table>().ToArray();
        foreach (var table in tables)
        {
            var labels = table.Rows.OfType<Row>().First(row => CellText(row.Cells[0]) is "Хвилина" or "Час старту");
            var headers = labels.Cells.OfType<Cell>().Select(CellText).ToArray();
            var name = Array.IndexOf(headers, "Учасник");
            Assert.Equal("№", headers[name - 1]);
            Assert.Equal("Чип", headers[name - 2]);
            Assert.Equal(180, table.Columns.OfType<Column>().Sum(column => column.Width.Millimeter), precision: 2);
        }
        foreach (var (participant, number) in new[] { ("Коваль Ірина", "2147483647"), ("Лисенко Ольга", ""), ("Коваль Марія", "51") })
        {
            var cells = Assert.Single(tables.SelectMany(table => table.Rows.OfType<Row>()),
                row => row.Cells.OfType<Cell>().Any(cell => CellText(cell) == participant)).Cells.OfType<Cell>().Select(CellText).ToArray();
            Assert.Equal(number, cells[Array.IndexOf(cells, participant) - 1]);
        }

        using var pdf = PdfReader.Open(new MemoryStream(StartProtocolPdf.Create(Competition, protocol, format)), PdfDocumentOpenMode.Import);
        Assert.Equal(1, pdf.PageCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MinutePdfMergesFiveStartsAndOnlyShowsSecondsWhenNeeded(bool showSeconds)
    {
        var entries = Enumerable.Range(1, 5)
            .Select(index => Entry(index, 1, "Еліта", "Довга", $"Учасник {index}", "Компас",
                new TimeOnly(10, 2, showSeconds ? index * 10 : 0)) with { Chip = 8022220 + index })
            .Append(Entry(6, 2, "Юніори", "Коротка", "Коваль Ірина", "Січ", new TimeOnly(10, 4)))
            .Append(Entry(7, 2, "Юніори", "Коротка", "Дорош Андрій", "Січ", null) with { Chip = 8002886 })
            .ToArray();
        var protocol = Protocol(entries);
        var document = StartProtocolPdf.CreateDocument(Competition, protocol, StartProtocolFormat.Minute);
        var table = Assert.Single(document.Sections[0].Elements.OfType<Table>());
        var expectedHeader = showSeconds
            ? new[] { "Хвилина", "с", "", "Чип", "Учасник", "Група", "Клуб" }
            : ["Хвилина", "", "Чип", "Учасник", "Група", "Клуб"];
        Assert.Equal(expectedHeader, table.Rows[0].Cells.OfType<Cell>().Select(CellText));
        Assert.Equal(4, table.Rows[1].Cells[0].MergeDown);
        Assert.Equal(4, table.Rows[1].KeepWith);
        Assert.Equal(["10:02", "", "", "", "", "10:04", "Без стартового часу", "-"],
            table.Rows.OfType<Row>().Skip(1).Select(row => CellText(row.Cells[0])));
        var chipColumn = Array.IndexOf(expectedHeader, "Чип");
        var markColumn = chipColumn - 1;
        Assert.Equal(8, table.Columns[markColumn].Width.Millimeter, precision: 2);
        var markLabel = Assert.Single(table.Rows[0].Cells[markColumn].Elements.OfType<Paragraph>());
        Assert.Single(markLabel.Elements.OfType<MigraDoc.DocumentObjectModel.Shapes.Image>());
        Assert.All(table.Rows.OfType<Row>().Where(row => row.Cells[0].MergeRight == 0),
            row => Assert.Equal("", CellText(row.Cells[markColumn])));
        Assert.Equal(["8022221", "8022222", "8022223", "8022224", "8022225", "-", "8002886"],
            table.Rows.OfType<Row>().Skip(1).Where(row => row.Cells[0].MergeRight == 0).Select(row => CellText(row.Cells[chipColumn])));
        if (showSeconds)
            Assert.Equal(["10", "20", "30", "40", "50", "00"], table.Rows.OfType<Row>().Skip(1).Take(6).Select(row => CellText(row.Cells[1])));
    }

    [Fact]
    public void ClubPdfKeepsClubsTogetherWhenTheyFitOnOnePage()
    {
        var entries = MakeClub("Альфа", 1, 28).Concat(MakeClub("Буревій", 29, 24)).Concat(MakeClub("Великий клуб", 53, 70));
        var document = StartProtocolPdf.CreateDocument(Competition, Protocol(entries.ToArray()), StartProtocolFormat.Club);
        var renderer = new DocumentRenderer(document);
        renderer.PrepareDocument();

        var pages = Enumerable.Range(1, renderer.FormattedDocument!.PageCount)
            .Select(page => renderer.GetDocumentObjectsFromPage(page).OfType<Table>()
                .Select(table => CellText(table.Rows[0].Cells[0])).ToArray()).ToArray();
        Assert.Equal(0, Array.FindIndex(pages, page => page.Contains("Альфа")));
        Assert.Equal(1, Array.FindIndex(pages, page => page.Contains("Буревій")));
        Assert.Single(pages, page => page.Contains("Буревій"));
        Assert.True(pages.Count(page => page.Contains("Великий клуб")) > 1);
        using var rendered = PdfReader.Open(new MemoryStream(StartProtocolPdf.Create(Competition, Protocol(entries.ToArray()), StartProtocolFormat.Club)),
            PdfDocumentOpenMode.Import);
        Assert.Equal(pages.Length, rendered.PageCount);

        static IEnumerable<StartProtocolEntry> MakeClub(string name, int startId, int count) =>
            Enumerable.Range(startId, count).Select(id => Entry(id, 1, "Еліта", "Довга", $"Учасник {id:D3}", name,
                id % 11 == 0 ? null : new TimeOnly(10, 0).AddMinutes(id)) with { Chip = 8000000 + id });
    }

    [Fact]
    public void ClubPdfStartsTheFirstClubBelowTheTitleWhenTheyNeedTwoPages()
    {
        var entries = Enumerable.Range(1, 46).Select(id => Entry(id, 1, "Еліта", "Довга", $"Учасник {id:D3}", "Компас",
            new TimeOnly(10, 0))).ToArray();
        var document = StartProtocolPdf.CreateDocument(Competition, Protocol(entries), StartProtocolFormat.Club);
        var renderer = new DocumentRenderer(document);
        renderer.PrepareDocument();

        Assert.Equal(2, renderer.FormattedDocument!.PageCount);
        Assert.Single(renderer.GetDocumentObjectsFromPage(1).OfType<Table>());
        Assert.Single(renderer.GetDocumentObjectsFromPage(2).OfType<Table>());
    }

    [Fact]
    public void MinutePdfCanPaginateAnOversizedMinute()
    {
        var entries = Enumerable.Range(1, 60)
            .Select(index => Entry(index, 1, "Еліта", "Довга", $"Учасник {index:D2}", "Компас", new TimeOnly(10, 0)))
            .ToArray();
        var protocol = Protocol(entries);
        var document = StartProtocolPdf.CreateDocument(Competition, protocol, StartProtocolFormat.Minute);
        var table = Assert.Single(document.Sections[0].Elements.OfType<Table>());
        var rows = table.Rows.OfType<Row>().Skip(1).ToArray();
        Assert.Equal(60, rows.Length);
        var blockStarts = rows.Where(row => CellText(row.Cells[0]) == "10:00").ToArray();
        Assert.True(blockStarts.Length > 1);
        Assert.Equal(rows.Length, blockStarts.Sum(row => row.Cells[0].MergeDown + 1));
        using var rendered = PdfReader.Open(new MemoryStream(StartProtocolPdf.Create(Competition, protocol, StartProtocolFormat.Minute)),
            PdfDocumentOpenMode.Import);
        Assert.True(rendered.PageCount > 1);
    }

    [Fact]
    public async Task ExportRendersMultiplePagesAndDoesNotOverwriteAnExistingPdf()
    {
        var entries = Enumerable.Range(1, 120)
            .Select(index => Entry(index, 1, "Еліта", "Довга", $"Учасник {index}", "Компас",
                index < 118 ? new TimeOnly(10, 0).AddMinutes(index) : null)).ToArray();
        var pdf = StartProtocolPdf.Create(Competition, Protocol(entries), StartProtocolFormat.Group);
        using var rendered = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        Assert.True(rendered.PageCount > 1);
        Assert.Equal("Весняний старт", rendered.Info.Title);

        var folder = Directory.CreateTempSubdirectory("punchdesk-start-export-test-");
        try
        {
            var path = await StartProtocolExportDialog.SaveNewPdf(folder.FullName, "Старт", pdf);
            var copy = await StartProtocolExportDialog.SaveNewPdf(folder.FullName, "Старт", [1, 2, 3]);
            Assert.Equal("Старт (2).pdf", Path.GetFileName(copy));
            Assert.Equal(pdf, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
            Assert.Equal(2, folder.GetFiles().Length);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static StartProtocol Protocol(params StartProtocolEntry[] entries) => new(1, 2, true, [], new Dictionary<long, int>(), entries);

    private static StartProtocolEntry Entry(long id, long groupId, string group, string course, string name, string club, TimeOnly? time)
    {
        var nameParts = name.Split(' ', 2);
        return new(id, groupId, group, groupId, null, null, nameParts[0], nameParts[1], club, time) { CourseName = course };
    }

    private static string CellText(Cell cell) => string.Join("\n", cell.Elements.OfType<Paragraph>().Select(ParagraphText));

    private static string ParagraphText(Paragraph paragraph) => string.Concat(paragraph.Elements.OfType<Text>().Select(text => text.Content));
}
