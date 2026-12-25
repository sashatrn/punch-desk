using System.Net.ServerSentEvents;
using System.Text.Json;
using Avalonia.Controls;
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
using Xunit;

namespace PunchDesk.Tests;

public sealed partial class RelayTests
{
    [Fact]
    public async Task LiveRelayAndPdfSharePlacesTimesAndStatusesAndRefreshAfterDeletion()
    {
        var store = Open();
        var race = CreateRelayField(store);
        SimulateRelay(store, race);
        await using var server = await LiveResultsServer.StartAsync(store);
        using var client = new HttpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var address = server.GetAddress(race);
        await using var stream = await client.GetStreamAsync(new Uri(address, "events"), timeout.Token);
        await using var events = SseParser.Create(stream).EnumerateAsync(timeout.Token).GetAsyncEnumerator(timeout.Token);
        Assert.True(await events.MoveNextAsync());
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var live = JsonSerializer.Deserialize<StageResultsReport>(events.Current.Data, options)!;
        Assert.True(live.IsRelay);
        Assert.True(live.Simulated);

        var report = StageResultsReport.Load(store, race)!;
        var document = ResultsPdf.CreateDocument(report);
        var table = Assert.Single(document.Sections[0].Elements.OfType<Table>());
        var rows = Assert.Single(live.Groups).Rows;
        Assert.Equal(new int?[] { 1, 2, null }, rows.Select(row => row.Place));
        foreach (var row in rows)
        {
            var match = Assert.Single(table.Rows.OfType<Row>(), item => Text(item.Cells[1]) == row.Name);
            Assert.Equal(row.Place?.ToString() ?? "-", Text(match.Cells[0]));
            Assert.Equal(row.Time ?? "-", Text(match.Cells[3]));
            Assert.Equal(row.Status, Text(match.Cells[4]));
            Assert.Equal(2, row.Legs!.Count);
            Assert.All(row.Legs, leg => Assert.Equal("Коваль", leg.FamilyName));
        }
        Assert.Single(table.Rows.OfType<Row>(), row => Text(row.Cells[2]) == "Коваль 2 · Друга");
        using var resultsPdf = PdfReader.Open(new MemoryStream(ResultsPdf.Create(report)), PdfDocumentOpenMode.Import);
        Assert.Equal(1, resultsPdf.PageCount);

        var first = store.GetRelaySnapshot(race)!.Teams[0];
        store.SetReadoutDeleted(race, first.Legs[0].ReadoutId!.Value, true);
        Assert.True(await events.MoveNextAsync());
        live = JsonSerializer.Deserialize<StageResultsReport>(events.Current.Data, options)!;
        var changed = Assert.Single(Assert.Single(live.Groups).Rows, row => row.Name.StartsWith("№ 1"));
        Assert.Null(changed.Place);
        Assert.Equal("1/2 зчиток", changed.Progress);
        Assert.Contains("Очікує зчитку", changed.Status);
        Assert.All(changed.Legs!, leg => Assert.Null(leg.Time));

        store.SetReadoutDeleted(race, first.Legs[0].ReadoutId!.Value, false);
        Assert.True(await events.MoveNextAsync());
        live = JsonSerializer.Deserialize<StageResultsReport>(events.Current.Data, options)!;
        var restored = Assert.Single(Assert.Single(live.Groups).Rows, row => row.Name.StartsWith("№ 1"));
        Assert.Equal(1, restored.Place);
        Assert.All(restored.Legs!, leg => Assert.NotNull(leg.Time));
    }

    [Fact]
    public void RelayStartPdfShowsGroupStartAndOrderedLegsWithTheirCoursesAndChips()
    {
        var store = Open();
        var race = CreateRelayField(store);
        var snapshot = store.GetRelaySnapshot(race)!;
        var chips = store.GetParticipants(race).ToDictionary(row => row.Id, row => row.Chip);
        var document = RelayStartPdf.CreateDocument(snapshot, chips);
        var section = document.Sections[0];
        var table = Assert.Single(section.Elements.OfType<Table>());
        Assert.True(table.Rows[0].HeadingFormat);
        Assert.Equal("Відкрита · Старт 10:00", Text(table.Rows[0].Cells[0]));
        Assert.Equal(new[] { "1", "Команда 1", "1", "Перша", "8000001", "Коваль 1" }, table.Rows[2].Cells.OfType<Cell>().Select(Text));
        Assert.Equal(new[] { "1", "Команда 1", "2", "Друга", "8000002", "Коваль 2" }, table.Rows[3].Cells.OfType<Cell>().Select(Text));
        using var pdf = PdfReader.Open(new MemoryStream(RelayStartPdf.Create(snapshot, chips)), PdfDocumentOpenMode.Import);
        Assert.Equal(1, pdf.PageCount);
    }

    [AvaloniaFact]
    public async Task RelayJournalShowsTeamProgressAndTheSelectedLegCourse()
    {
        var store = Open();
        var race = CreateRelayField(store);
        SimulateRelay(store, race);
        var window = new MainWindow(store);
        window.Show();
        try
        {
            window.FindControl<Button>("TeamRogaineNav")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(window.FindControl<Grid>("RelayTeamsPage")!.IsVisible);
            window.FindControl<Button>("ReadoutsNav")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var grid = window.FindControl<DataGrid>("ReadoutsGrid")!;
            grid.SelectedItem = grid.ItemsSource!.OfType<ReadoutListRow>().Single(row => row.Readout.Chip == 8_000_002);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var progress = window.FindControl<TextBlock>("RelayJournalStatus")!;
            Assert.Contains("Команда 1 · 2/2", progress.Text);
            var details = window.FindControl<ReadoutDetails>("JournalReadoutDetails")!;
            Assert.Contains("Друга", details.FindControl<TextBlock>("ReadoutCaption")!.Text);
        }
        finally
        {
            window.Close();
        }
    }

    private static string Text(Cell cell) => string.Concat(cell.Elements.OfType<Paragraph>().Select(Text));
    private static string Text(Paragraph paragraph) => string.Concat(paragraph.Elements.OfType<Text>().Select(text => text.Content));
}
