using System.Net;
using System.Net.ServerSentEvents;
using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using PdfSharp.Pdf.IO;
using PunchDesk.Data;
using PunchDesk.LiveResults;
using PunchDesk.Reports;
using PunchDesk.Views;
using SkiaSharp;
using Xunit;
using PdfImage = MigraDoc.DocumentObjectModel.Shapes.Image;

namespace PunchDesk.Tests;

public sealed class PdfAppearanceTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("punchdesk-appearance-test-");
    private string DatabasePath => Path.Combine(_directory.FullName, "event.db");
    private static readonly DateOnly Date = new(2027, 4, 17);

    [AvaloniaFact]
    public async Task CompetitionMenuEditsAndCancelsAppearanceWithoutAffectingOtherCompetitions()
    {
        var store = new EventStore(DatabasePath);
        var race = store.AddCompetition("Весняний старт", Date);
        var other = store.AddCompetition("Інше змагання", Date);
        store.RememberCompetition(race);
        var logo = Logo(70, 50, SKColors.Orange);
        store.SavePdfAppearance(race, new PdfAppearance(logo, ChiefJudge: "Іван Петренко"));
        var window = new MainWindow(store);
        window.Show();
        try
        {
            var draft = OpenDialog();
            Assert.NotNull(draft.FindControl<Avalonia.Controls.Image>("LeftLogo")!.Source);
            Assert.NotNull(draft.FindControl<Button>("PreviewButton"));
            var secretary = draft.FindControl<TextBox>("Secretary")!;
            Assert.Equal("Головний секретар", AutomationProperties.GetName(secretary));
            secretary.Text = "Олена Коваль";
            Click(draft, "RemoveLeft");
            draft.Close();
            await Dispatcher.UIThread.InvokeAsync(() => { });
            Assert.Equal(logo, store.GetPdfAppearance(race).LeftLogo);
            Assert.Empty(store.GetPdfAppearance(race).Secretary);

            draft = OpenDialog();
            draft.FindControl<TextBox>("Secretary")!.Text = "  Олена Коваль  ";
            Click(draft, "RemoveLeft");
            Click(draft, "SaveButton");
            var saved = new EventStore(DatabasePath).GetPdfAppearance(race);
            Assert.Null(saved.LeftLogo);
            Assert.Equal("Іван Петренко", saved.ChiefJudge);
            Assert.Equal("Олена Коваль", saved.Secretary);
            Assert.Equal(new PdfAppearance(), store.GetPdfAppearance(other));
        }
        finally
        {
            window.Close();
        }

        PdfAppearanceDialog OpenDialog()
        {
            if (NativeMenu.GetMenu(window) is { } menu)
            {
                var competition = Assert.Single(menu.Items.OfType<NativeMenuItem>(), item => item.Header == "Змагання");
                var command = Assert.Single(competition.Menu!.Items.OfType<NativeMenuItem>(), item => item.Header == "Оформлення PDF…");
                ((INativeMenuItemExporterEventsImplBridge)command).RaiseClicked();
            }
            else
                window.FindControl<MenuItem>("PdfAppearanceMenu")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            return Assert.Single(window.OwnedWindows.OfType<PdfAppearanceDialog>());
        }

        static void Click(Window host, string name) => host.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    [Fact]
    public async Task LogoImportNormalizesRasterImagesAndRejectsUnsupportedInput()
    {
        await using var source = new MemoryStream(Logo(1000, 250, SKColors.Transparent, SKEncodedImageFormat.Jpeg));
        var normalized = await ProtocolLogo.ReadAsync(source);
        using var bitmap = SKBitmap.Decode(normalized);
        Assert.Equal(600, bitmap.Width);
        Assert.Equal(150, bitmap.Height);
        await using var invalid = new MemoryStream("<svg/>"u8.ToArray());
        await Assert.ThrowsAsync<InvalidDataException>(() => ProtocolLogo.ReadAsync(invalid));
    }

    [Fact]
    public void AllPdfProtocolsRenderBothLogosAndOfficialsAfterTheTables()
    {
        var store = new EventStore(DatabasePath);
        var race = store.AddCompetition("Весняний старт", Date);
        store.AddClass(race, "Ж21", store.AddCourse(race, "Середня", "31"));
        store.AddParticipants(race, [new ParticipantRow { FamilyName = "Гнатюк", GivenName = "Ірина", ClassName = "Ж21", Club = "Компас" }]);
        var competition = Assert.Single(store.GetCompetitions());
        var start = store.GetStartProtocol(race);
        var appearance = new PdfAppearance(Logo(180, 50, SKColors.Orange), Logo(50, 130, SKColors.SteelBlue), "Іван Петренко", "Олена Коваль");
        var stage = StageResultsReport.Load(store, race)!;
        var overall = new OverallResultsReport(competition.DisplayName, false, false, "Сума часу", "Час", ["Перший", "Другий"],
            [new("Ж21", [new(1, "Гнатюк Ірина", "Компас", [new("20:00", null), new("22:00", null)], "42:00", "OK")])]);
        var documents = Enum.GetValues<StartProtocolFormat>()
            .Select(format => StartProtocolPdf.CreateDocument(competition, start, format, appearance))
            .Append(ResultsPdf.CreateDocument(stage, appearance)).Append(OverallResultsPdf.CreateDocument(overall, appearance));
        foreach (var document in documents)
        {
            var section = document.Sections[0];
            var heading = Assert.IsType<Table>(section.Elements[0]);
            var left = LogoImage(heading.Rows[0].Cells[0]);
            var right = LogoImage(heading.Rows[0].Cells[2]);
            Assert.True(left.Width > left.Height);
            Assert.True(right.Width < right.Height);
            Assert.Contains("Весняний старт", CellText(heading.Rows[0].Cells[1]));

            var signatures = Assert.IsType<Table>(section.Elements[^1]);
            Assert.Equal(RowAlignment.Center, signatures.Rows.Alignment);
            Assert.Collection(signatures.Rows.OfType<Row>(),
                judge => AssertSignature(judge, "Головний суддя", "Іван Петренко"),
                secretary => AssertSignature(secretary, "Головний секретар", "Олена Коваль"));
            Assert.Equal(1, signatures.Rows[0].KeepWith);

            using var pdf = PdfReader.Open(new MemoryStream(ReportPdf.Render(document)), PdfDocumentOpenMode.Import);
            Assert.Equal(1, pdf.PageCount);
        }

        var oneSide = ResultsPdf.CreateDocument(stage, new PdfAppearance(RightLogo: appearance.RightLogo, Secretary: appearance.Secretary));
        var oneSideHeading = Assert.IsType<Table>(oneSide.Sections[0].Elements[0]);
        Assert.Empty(oneSideHeading.Rows[0].Cells[0].Elements);
        var secretaryOnly = Assert.Single(Assert.IsType<Table>(oneSide.Sections[0].Elements[^1]).Rows.OfType<Row>());
        AssertSignature(secretaryOnly, "Головний секретар", "Олена Коваль");
        Assert.IsType<Paragraph>(ResultsPdf.CreateDocument(stage, new PdfAppearance()).Sections[0].Elements[0]);

        static PdfImage LogoImage(Cell cell) => Assert.Single(Assert.Single(cell.Elements.OfType<Paragraph>()).Elements.OfType<PdfImage>());
        static string CellText(Cell cell) => string.Concat(cell.Elements.OfType<Paragraph>()
            .SelectMany(paragraph => paragraph.Elements.OfType<Text>()).Select(text => text.Content));
        static void AssertSignature(Row row, string role, string name)
        {
            Assert.Equal(role, CellText(row.Cells[0]));
            Assert.True(string.IsNullOrWhiteSpace(CellText(row.Cells[1])));
            Assert.True(Assert.Single(row.Cells[1].Elements.OfType<Paragraph>()).Format.Borders.Bottom.Width.Point > 0);
            Assert.Equal(name, CellText(row.Cells[2]));
        }
    }

    [Fact]
    public async Task LiveResultsServeCompetitionLogosAndRefreshThemThroughSse()
    {
        var store = new EventStore(DatabasePath);
        var race = store.AddCompetition("Весняний старт", Date);
        var other = store.AddCompetition("Інше змагання", Date);
        var secondDay = store.AddStage(race, "Другий день", Date.AddDays(1));
        var scope = store.ForStage(secondDay);
        var left = Logo(85, 35, SKColors.Orange);
        var right = Logo(30, 65, SKColors.SteelBlue);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;

        await using var server = await LiveResultsServer.StartAsync(store);
        using var client = new HttpClient { BaseAddress = server.GetAddress(race, secondDay.Id) };
        using var response = await client.GetAsync("events", HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        await using var events = SseParser.Create(stream).EnumerateAsync(token).GetAsyncEnumerator(token);
        Assert.Equal(JsonValueKind.Null, (await Next()).GetProperty("logos").ValueKind);

        scope.SavePdfAppearance(race, new PdfAppearance(left, right, "Іван Петренко"));
        var changed = (await Next()).GetProperty("logos");
        var url = changed.GetProperty("left").GetString()!;
        using var image = await client.GetAsync(url, token);
        Assert.Equal("image/png", image.Content.Headers.ContentType!.MediaType);
        Assert.Equal(left, await image.Content.ReadAsByteArrayAsync(token));
        var summary = new Uri(server.GetAddress(race), "summary/standings");
        using var summaryJson = JsonDocument.Parse(await client.GetStringAsync(summary, token));
        Assert.Equal(url, summaryJson.RootElement.GetProperty("logos").GetProperty("left").GetString());

        store.SavePdfAppearance(race, new PdfAppearance(right, null, "Іван Петренко"));
        var replacement = (await Next()).GetProperty("logos");
        var replacementUrl = replacement.GetProperty("left").GetString();
        Assert.NotEqual(url, replacementUrl);
        Assert.Equal(right, await client.GetByteArrayAsync(replacementUrl, token));
        Assert.Equal(JsonValueKind.Null, replacement.GetProperty("right").ValueKind);
        foreach (var path in new[] { $"/results/{race}/logos/right.png", $"/results/{other}/logos/left.png", $"/results/{race}/logos/unknown.png" })
        {
            using var missing = await client.GetAsync(path, token);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }

        store.SavePdfAppearance(race, new PdfAppearance());
        Assert.Equal(JsonValueKind.Null, (await Next()).GetProperty("logos").ValueKind);

        async Task<JsonElement> Next()
        {
            Assert.True(await events.MoveNextAsync());
            using var json = JsonDocument.Parse(events.Current.Data);
            return json.RootElement.Clone();
        }
    }

    private static byte[] Logo(int width, int height, SKColor color, SKEncodedImageFormat format = SKEncodedImageFormat.Png)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(color);
        using var image = bitmap.Encode(format, 95);
        return image.ToArray();
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
