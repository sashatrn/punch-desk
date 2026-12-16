using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using PdfSharp.Pdf.IO;
using PunchDesk.Data;
using PunchDesk.Reports;
using Xunit;

namespace PunchDesk.Tests;

public sealed class ResultsPdfTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PdfUsesTheSharedStandingsFormattingAndScoringMode(bool showPoints)
    {
        var competition = new Competition(1, "Весняний старт", new DateOnly(2027, 4, 17))
        {
            Scoring = showPoints ? ResultScoring.ThousandPoints : ResultScoring.None
        };
        var snapshot = new ResultSnapshot(competition, true, [new ResultGroup("Ж21",
        [
            new IndividualResult("Коваль Ірина", "Компас", ReadoutStatus.Ok, TimeSpan.FromSeconds(3900.25),
                Place: 2, Behind: TimeSpan.FromSeconds(30.125), Points: showPoints ? 992 : null),
            new IndividualResult("Лисенко Ольга", "", ReadoutStatus.CourseError, TimeSpan.FromMinutes(18))
        ])]);
        var report = IndividualResultsReport.From(snapshot);
        var section = ResultsPdf.CreateDocument(report).Sections[0];
        var table = Assert.Single(section.Elements.OfType<Table>());
        Assert.Equal(PageFormat.A4, section.PageSetup.PageFormat);
        Assert.True(table.Rows[0].HeadingFormat);
        Assert.True(table.Rows[1].HeadingFormat);
        Assert.Equal("Ж21", CellText(table.Rows[0].Cells[0]));
        Assert.Equal(showPoints, table.Rows[1].Cells.OfType<Cell>().Any(cell => CellText(cell) == "Бали"));

        Assert.Equal(showPoints
            ? ["2", "Коваль Ірина", "Компас", "1:05:00,25", "+00:30,125", "992", "Зараховано"]
            : new[] { "2", "Коваль Ірина", "Компас", "1:05:00,25", "+00:30,125", "Зараховано" },
            table.Rows[2].Cells.OfType<Cell>().Select(CellText));
        Assert.Equal(showPoints
            ? ["-", "Лисенко Ольга", "-", "18:00", "-", "-", "Помилки на дистанції"]
            : new[] { "-", "Лисенко Ольга", "-", "18:00", "-", "Помилки на дистанції" },
            table.Rows[3].Cells.OfType<Cell>().Select(CellText));
    }

    [Fact]
    public void PdfRendersAnEmptyCompetitionAndPaginatesALongGroup()
    {
        var emptyReport = new IndividualResultsReport("Порожнє змагання", "17.04.2027", false, false, []);
        using (var empty = ReadPdf(emptyReport))
        {
            Assert.Equal(1, empty.PageCount);
            Assert.Equal(emptyReport.Title, empty.Info.Title);
        }

        var rows = Enumerable.Range(1, 160).Select(index =>
            new IndividualResultsReport.Row(index, $"Учасник {index}", "Компас", null, "25:00", null, "Зараховано")).ToArray();
        var largeReport = emptyReport with { Groups = [new IndividualResultsReport.Group("Ж21", rows)] };
        using var large = ReadPdf(largeReport);
        Assert.True(large.PageCount > 1);
        Assert.Equal(595, large.Pages[0].Width.Point, precision: 0);
        Assert.Equal(842, large.Pages[0].Height.Point, precision: 0);
    }

    private static string CellText(Cell cell) => Assert.IsType<Text>(Assert.IsType<Paragraph>(cell.Elements[0]).Elements[0]).Content;

    private static PdfSharp.Pdf.PdfDocument ReadPdf(IndividualResultsReport report) =>
        PdfReader.Open(new MemoryStream(ResultsPdf.Create(report)), PdfDocumentOpenMode.Import);
}
