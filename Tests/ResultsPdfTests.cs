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
            new IndividualResult("Коваль Ірина", "Компас", ReadoutStatus.Ok, TimeSpan.FromSeconds(3899.5),
                Place: 2, Behind: TimeSpan.FromSeconds(30.125), Points: showPoints ? 992 : null),
            new IndividualResult("Лисенко Ольга", "", ReadoutStatus.CourseError, TimeSpan.FromMinutes(18))
        ])]);
        var report = StageResultsReport.From(snapshot);
        var section = ResultsPdf.CreateDocument(report).Sections[0];
        var table = Assert.Single(section.Elements.OfType<Table>());
        Assert.Equal(PageFormat.A4, section.PageSetup.PageFormat);
        Assert.True(table.Rows[0].HeadingFormat);
        Assert.True(table.Rows[1].HeadingFormat);
        Assert.Equal("Ж21", CellText(table.Rows[0].Cells[0]));
        Assert.Equal(showPoints, table.Rows[1].Cells.OfType<Cell>().Any(cell => CellText(cell) == "Бали"));

        Assert.Equal(showPoints
            ? ["2", "Коваль Ірина", "Компас", "1:05:00", "+00:30", "992", "OK"]
            : new[] { "2", "Коваль Ірина", "Компас", "1:05:00", "+00:30", "OK" },
            table.Rows[2].Cells.OfType<Cell>().Select(CellText));
        Assert.Equal(showPoints
            ? ["-", "Лисенко Ольга", "-", "18:00", "-", "-", "Помилки на дистанції"]
            : new[] { "-", "Лисенко Ольга", "-", "18:00", "-", "Помилки на дистанції" },
            table.Rows[3].Cells.OfType<Cell>().Select(CellText));
    }

    [Fact]
    public void PdfUsesTheSameTeamRowsEvenWhenTheIndividualPointsColumnIsHidden()
    {
        var competition = new Competition(1, "Весняний старт", new DateOnly(2027, 4, 17)) { TeamScoring = TeamScoring.Military };
        var snapshot = new ResultSnapshot(competition, false, [new ResultGroup("ВВНЗ",
            [new IndividualResult("Коваль Ірина", "Академія", ReadoutStatus.Ok, TimeSpan.FromMinutes(20), Place: 1)])]);
        var report = StageResultsReport.From(snapshot);
        var tables = ResultsPdf.CreateDocument(report).Sections[0].Elements.OfType<Table>().ToArray();
        Assert.Equal(2, tables.Length);
        Assert.False(report.ShowPoints);
        Assert.Equal(["Місце", "Команда", "Бали"], tables[1].Rows[0].Cells.OfType<Cell>().Select(CellText));
        Assert.Equal(["1", "Академія", "45"], tables[1].Rows[1].Cells.OfType<Cell>().Select(CellText));
        using var pdf = ReadPdf(report);
        Assert.Equal(1, pdf.PageCount);
    }

    [Fact]
    public void PdfRendersAnEmptyCompetitionAndPaginatesALongGroup()
    {
        var emptyReport = new StageResultsReport("Порожнє змагання", "17.04.2027", false, false, []);
        using (var empty = ReadPdf(emptyReport))
        {
            Assert.Equal(1, empty.PageCount);
            Assert.Equal(emptyReport.Title, empty.Info.Title);
        }

        var rows = Enumerable.Range(1, 160).Select(index =>
            new StageResultsReport.Row(index, $"Учасник {index}", "Компас", null, "25:00", null, "OK")).ToArray();
        var largeReport = emptyReport with { Groups = [new StageResultsReport.Group("Ж21", rows)] };
        using var large = ReadPdf(largeReport);
        Assert.True(large.PageCount > 1);
        Assert.Equal(595, large.Pages[0].Width.Point, precision: 0);
        Assert.Equal(842, large.Pages[0].Height.Point, precision: 0);
    }

    [Fact]
    public void TeamRogainePdfPaginatesALargeRosterWithoutRepeatingTheResult()
    {
        var members = Enumerable.Range(1, 180).Select(index => $"Прізвище{index:000} Ім’я").ToArray();
        var row = new StageResultsReport.Row(1, "№ 1 · Команда", "", null, "36:27", null, "OK")
        {
            Members = members, Collected = 120, Penalty = 0, Net = 120
        };
        var report = new StageResultsReport("Командний рогейн", "17.04.2027", false, false, [new("Група", [row])])
        {
            IsTeamRogaine = true, RogaineRules = "Командний рогейн"
        };
        var table = Assert.Single(ResultsPdf.CreateDocument(report).Sections[0].Elements.OfType<Table>());
        var rows = table.Rows.OfType<Row>().Skip(2).ToArray();
        Assert.Equal(members, rows.SelectMany(item => CellText(item.Cells[2]).Split(", ")));
        Assert.Equal("120", CellText(rows[0].Cells[6]));
        Assert.All(rows.Skip(1), item => Assert.Empty(item.Cells[6].Elements.OfType<Paragraph>().SelectMany(paragraph => paragraph.Elements.OfType<Text>())));
        using var pdf = ReadPdf(report);
        Assert.True(pdf.PageCount > 1);
    }

    private static string CellText(Cell cell) => Assert.IsType<Text>(Assert.IsType<Paragraph>(cell.Elements[0]).Elements[0]).Content;

    private static PdfSharp.Pdf.PdfDocument ReadPdf(StageResultsReport report) =>
        PdfReader.Open(new MemoryStream(ResultsPdf.Create(report)), PdfDocumentOpenMode.Import);
}
