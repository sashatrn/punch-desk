using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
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
            Entry(1, 1, "Юніори", "Довга", "Коваль Ірина", "Компас", new TimeOnly(10, 2, 30)),
            Entry(2, 2, "Еліта", "Коротка", "Лисенко Ольга", "Січ", new TimeOnly(10, 0)),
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
        Assert.Equal(2, cells.Count(text => text == "10:02:30"));
        Assert.Equal(unassignedBlocks, cells.Count(text => text == "Без стартового часу"));
        foreach (var entry in protocol.Entries)
            Assert.Single(cells, text => text == entry.Participant);

        if (format == StartProtocolFormat.Minute)
        {
            Assert.Equal(["10:00", "10:02:30", "10:02:30", "Без стартового часу", "-", "-"],
                rows.Skip(1).Select(row => CellText(row.Cells[0])));
        }
        else if (format == StartProtocolFormat.Group)
        {
            Assert.Equal("Еліта", ParagraphText((Paragraph)tables[0].Rows[0].Cells[0].Elements[0]));
            Assert.Contains("Коротка · Учасників: 3 · Перший старт: 10:00 · Останній старт: 10:02:30", cells[0]);
        }
        else
        {
            Assert.Equal("Без клубу", CellText(tables[^1].Rows[0].Cells[0]));
        }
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

    private static StartProtocolEntry Entry(long id, long groupId, string group, string course, string name, string club, TimeOnly? time) =>
        new(id, groupId, group, groupId, null, null, name, club, time) { CourseName = course };

    private static string CellText(Cell cell) => string.Join("\n", cell.Elements.OfType<Paragraph>().Select(ParagraphText));

    private static string ParagraphText(Paragraph paragraph) => string.Concat(paragraph.Elements.OfType<Text>().Select(text => text.Content));
}
