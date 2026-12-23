using System.Net;
using System.Net.ServerSentEvents;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using PdfSharp.Pdf.IO;
using PunchDesk.Data;
using PunchDesk.LiveResults;
using PunchDesk.Reports;
using PunchDesk.Views;
using Xunit;

namespace PunchDesk.Tests;

public sealed class OverallResultsTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("punchdesk-overall-");
    private string DatabasePath => Path.Combine(_directory.FullName, "test.db");
    private static readonly DateOnly RaceDate = new(2027, 4, 17);
    private static readonly DateTimeOffset Start = new(2027, 4, 17, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TimeTotalsSumDisplayedSecondsAndOnlyRankParticipantsWithEveryStageOk()
    {
        var store = new EventStore(DatabasePath);
        var competition = SetUp(store);
        var second = AddStage(store, competition);
        var dayTwo = store.ForStage(second);
        var secondStart = Start.AddDays(1);
        store.AddReadout(competition, Readout(801, Start, 30.5));
        store.AddReadout(competition, Readout(802, Start, 31));
        store.AddReadout(competition, Readout(803, Start, 32));
        store.AddReadout(competition, Readout(804, Start, 28));
        dayTwo.AddReadout(competition, Readout(801, secondStart, 30.5));
        dayTwo.AddReadout(competition, Readout(802, secondStart, 31));
        dayTwo.AddReadout(competition, Readout(803, secondStart, 32));
        var invalid = dayTwo.AddReadout(competition, Readout(804, secondStart, 28) with { Finish = null });

        var report = OverallResultsReport.From(store.GetOverallResults(competition)!);
        Assert.True(report.Provisional);
        var rows = Assert.Single(report.Groups).Rows;
        Assert.Equal([1, 1, 3, null, null], rows.Select(row => row.Place));
        Assert.Equal(["01:02", "01:02", "01:04", null, null], rows.Select(row => row.Total));
        Assert.All(rows[0].StageResults, cell => Assert.Equal("00:31", cell.Value));
        Assert.Equal("Неповна зчитка", rows[3].StageResults[1].Status);
        Assert.Equal("Очікує зчитку", rows[4].StageResults[1].Status);
        Assert.Equal("1 з 2 етапів OK", rows[3].Status);

        var corrected = dayTwo.AddReadout(competition, Readout(804, secondStart, 28) with { ReceivedAt = secondStart.AddHours(1) });
        Assert.Equal("00:56", OverallResultsReport.From(store.GetOverallResults(competition)!).Groups[0].Rows[0].Total);
        dayTwo.SetReadoutDeleted(competition, corrected, deleted: true);
        var restored = OverallResultsReport.From(store.GetOverallResults(competition)!).Groups[0].Rows;
        Assert.Equal(rows.Select(row => row.Total), restored.Select(row => row.Total));
        Assert.Equal(rows[3].StageResults, restored[3].StageResults);
        dayTwo.SetReadoutDeleted(competition, invalid, deleted: true);
        Assert.Equal("Очікує зчитку", OverallResultsReport.From(store.GetOverallResults(competition)!).Groups[0].Rows[3].StageResults[1].Status);
    }

    [Fact]
    public void StoresStageSelectionAndCompletionAndRecalculatesWithOnePointsMethod()
    {
        var store = new EventStore(DatabasePath);
        var competition = SetUp(store);
        var second = AddStage(store, competition);
        var third = AddStage(store, competition, offset: 2);
        var dayTwo = store.ForStage(second);
        store.SetResultScoring(competition, ResultScoring.ThousandPoints);
        store.AddReadout(competition, Readout(801, Start, 60));
        store.AddReadout(competition, Readout(802, Start, 75));
        dayTwo.AddReadout(competition, Readout(801, Start.AddDays(1), 90));
        dayTwo.AddReadout(competition, Readout(802, Start.AddDays(1), 84));
        dayTwo.AddReadout(competition, Readout(803, Start.AddDays(1), 70) with { Punches = [] });
        var excluded = store.GetParticipants(competition).Single(participant => participant.Chip == "804");
        dayTwo.SetStageParticipation(competition, excluded.Id, included: false);

        var defaults = store.GetOverallResultsSettings(competition);
        Assert.All(defaults.Stages, stage => Assert.True(stage.Included && !stage.Finished));
        var settings = new OverallResultsSettings(ResultScoring.SideBySide, defaults.Stages.Select(stage => stage with
        {
            Included = stage.Stage.Id != third.Id,
            Finished = stage.Stage.Id != third.Id
        }).ToArray());
        store.SetOverallResultsSettings(competition, settings);
        Assert.Throws<RegistrationException>(() => store.SetOverallResultsSettings(competition,
            settings with { Stages = settings.Stages.Select(stage => stage with { Included = false }).ToArray() }));

        store = new EventStore(DatabasePath);
        var saved = store.GetOverallResultsSettings(competition);
        Assert.Equal(settings.Scoring, saved.Scoring);
        Assert.Equal(settings.Stages, saved.Stages);
        var report = OverallResultsReport.From(store.GetOverallResults(competition)!);
        Assert.False(report.Provisional);
        Assert.Equal(2, report.Stages.Count);
        var rows = Assert.Single(report.Groups).Rows;
        Assert.Equal([1, 1, null, null, null], rows.Select(row => row.Place));
        Assert.Equal(["195", "195", "0", "0", "0"], rows.Select(row => row.Total));
        Assert.Equal(["100", "95"], rows[0].StageResults.Select(cell => cell.Value));
        Assert.Equal("Помилки на дистанції", rows[2].StageResults[1].Status);
        Assert.Equal("Не заявлений", rows[3].StageResults[1].Status);
        Assert.Equal("Без результату", rows[4].StageResults[1].Status);
        Assert.Equal(1000, store.GetResults(competition)!.Groups[0].Rows[0].Points);

        var document = OverallResultsPdf.CreateDocument(report);
        var table = Assert.Single(document.Sections[0].Elements.OfType<Table>());
        var total = Assert.IsType<Paragraph>(table.Rows[2].Cells[5].Elements[0]);
        Assert.Equal("195", Assert.IsType<Text>(total.Elements[0]).Content);
        using var pdf = PdfReader.Open(new MemoryStream(OverallResultsPdf.Create(report)), PdfDocumentOpenMode.Import);
        Assert.Single(pdf.Pages);
        Assert.True(pdf.Pages[0].Width > pdf.Pages[0].Height);

        var next = AddStage(store, competition, offset: 3);
        Assert.Contains(store.GetOverallResultsSettings(competition).Stages, stage => stage.Stage == next && stage.Included && !stage.Finished);
        Assert.Contains(store.GetOverallResults(competition)!.Stages, stage => !stage.Finished);
    }

    [Fact]
    public async Task SummaryTabAppearsForMultipleStagesAndStreamsNewReadoutsAndCorrections()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var store = new EventStore(DatabasePath);
        var competition = SetUp(store);
        await using var server = await LiveResultsServer.StartAsync(store);
        using var client = new HttpClient { BaseAddress = server.GetAddress(competition) };
        using var unavailable = await client.GetAsync("summary/", token);
        Assert.Equal(HttpStatusCode.NotFound, unavailable.StatusCode);
        Assert.Empty((await GetStandings("standings")).GetProperty("navigation").EnumerateArray());

        var second = AddStage(store, competition);
        var dayTwo = store.ForStage(second);
        using var summary = await client.GetAsync("summary/", token);
        summary.EnsureSuccessStatusCode();
        var navigation = (await GetStandings("standings")).GetProperty("navigation");
        Assert.Equal(3, navigation.GetArrayLength());
        Assert.Equal("Підсумок", navigation[2].GetProperty("name").GetString());

        using var streamResponse = await client.GetAsync("summary/events", HttpCompletionOption.ResponseHeadersRead, token);
        streamResponse.EnsureSuccessStatusCode();
        await using var stream = await streamResponse.Content.ReadAsStreamAsync(token);
        await using var events = SseParser.Create(stream).EnumerateAsync(token).GetAsyncEnumerator(token);
        var first = await Next();
        Assert.True(first.GetProperty("navigation")[2].GetProperty("current").GetBoolean());
        Assert.True(first.GetProperty("provisional").GetBoolean());

        store.AddReadout(competition, Readout(801, Start, 60));
        Assert.Equal("1 з 2 етапів OK", FirstRow(await Next()).GetProperty("status").GetString());
        var id = dayTwo.AddReadout(competition, Readout(801, Start.AddDays(1), 90));
        Assert.Equal("02:30", FirstRow(await Next()).GetProperty("total").GetString());
        dayTwo.SetReadoutDeleted(competition, id, deleted: true);
        Assert.Equal(JsonValueKind.Null, FirstRow(await Next()).GetProperty("place").ValueKind);
        dayTwo.SetReadoutDeleted(competition, id, deleted: false);
        Assert.Equal(1, FirstRow(await Next()).GetProperty("place").GetInt32());

        var settings = store.GetOverallResultsSettings(competition);
        store.SetOverallResultsSettings(competition, new OverallResultsSettings(ResultScoring.Military,
            settings.Stages.Select(stage => stage with { Included = stage.Stage.Id == second.Id, Finished = true }).ToArray()));
        var updated = await Next();
        Assert.False(updated.GetProperty("provisional").GetBoolean());
        Assert.Single(updated.GetProperty("stages").EnumerateArray());
        Assert.Equal("45", FirstRow(updated).GetProperty("total").GetString());
        streamResponse.Dispose();

        async Task<JsonElement> GetStandings(string path)
        {
            using var response = await client.GetAsync(path, token);
            response.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            return body.RootElement.Clone();
        }

        async Task<JsonElement> Next()
        {
            Assert.True(await events.MoveNextAsync());
            using var body = JsonDocument.Parse(events.Current.Data);
            return body.RootElement.Clone();
        }

        static JsonElement FirstRow(JsonElement snapshot) => snapshot.GetProperty("groups")[0].GetProperty("rows")[0];
    }

    [AvaloniaFact]
    public async Task SettingsDialogSavesStageChoicesAndMethod()
    {
        var store = new EventStore(DatabasePath);
        var competition = SetUp(store);
        AddStage(store, competition);
        var window = new Window();
        window.Show();
        try
        {
            var dialog = new OverallResultsDialog(store.GetOverallResultsSettings(competition));
            var result = dialog.ShowDialog<OverallResultsSettings?>(window);
            Dispatcher.UIThread.RunJobs();
            dialog.FindControl<ComboBox>("Method")!.SelectedIndex = 1;
            var choices = dialog.FindControl<ItemsControl>("StageChoices")!.GetVisualDescendants().OfType<CheckBox>().ToArray();
            Assert.Equal(4, choices.Length);
            choices[0].IsChecked = false;
            choices[3].IsChecked = true;
            var save = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button => button.IsDefault);
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var settings = Assert.IsType<OverallResultsSettings>(await result);
            Assert.Equal(ResultScoring.ThousandPoints, settings.Scoring);
            Assert.False(settings.Stages[0].Included);
            Assert.True(settings.Stages[1].Finished);
        }
        finally
        {
            window.Close();
        }
    }

    private static long SetUp(EventStore store)
    {
        var competition = store.AddCompetition("Весняний старт", RaceDate);
        store.AddCourse(competition, "Довга", "31");
        store.AddClass(competition, "Еліта", Assert.Single(store.GetCourses(competition)).Id);
        string[] names = ["Антонюк", "Бондар", "Гнатюк", "Демчук", "Коваль"];
        store.AddParticipants(competition, names.Select((name, index) => new ParticipantRow
        {
            FamilyName = name, GivenName = "Ірина", ClassName = "Еліта", Club = "Ліс", Chip = (801 + index).ToString()
        }).ToArray());
        return competition;
    }

    private static CompetitionStage AddStage(EventStore store, long competition, int offset = 1)
    {
        var stage = store.AddStage(competition, $"День {offset + 1}", RaceDate.AddDays(offset));
        var scoped = store.ForStage(stage);
        scoped.AddCourse(competition, "Довга", "31");
        var group = Assert.Single(scoped.GetClasses(competition));
        scoped.UpdateClass(competition, group.Id, group.Name, Assert.Single(scoped.GetCourses(competition)).Id);
        return stage;
    }

    private static CardReadoutInput Readout(int chip, DateTimeOffset start, double seconds) =>
        new(chip, start.AddMinutes(10), start, start.AddSeconds(seconds), [new(31, start.AddSeconds(10))]);

    public void Dispose() => _directory.Delete(recursive: true);
}
