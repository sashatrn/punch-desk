using System.Text;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using PdfSharp.Pdf.IO;
using PunchDesk.Data;
using PunchDesk.Reports;
using PunchDesk.Views;
using SkiaSharp;
using Xunit;

namespace PunchDesk.Tests;

public sealed class DiplomasPdfTests
{
    [Fact]
    public void IndividualDiplomasPreserveSharedPlacesAndOmitUnrankedResults()
    {
        var report = StageResultsReport.From(new ResultSnapshot(Competition(), false,
            [new("Ж21",
            [
                new("Коваль Ірина", "Компас", ReadoutStatus.Ok, TimeSpan.FromSeconds(25), Place: 1),
                new("Ємець Ольга", "Компас", ReadoutStatus.Ok, TimeSpan.FromSeconds(29), Place: 3),
                new("Гнатюк Анна", "Промінь", ReadoutStatus.Ok, TimeSpan.FromSeconds(29), Place: 3),
                new("Четверте місце", "", ReadoutStatus.Ok, TimeSpan.FromSeconds(32), Place: 4),
                new("Дискваліфікована", "", ReadoutStatus.CourseError, null)
            ])]));
        var entries = DiplomaResults.ForStage(report, AwardsGroupOrder.Default, onePerTeam: false);
        Assert.Equal(["Коваль Ірина", "Ємець Ольга", "Гнатюк Анна"], entries.Select(entry => entry.ParticipantName));
        Assert.Equal([1, 3, 3], entries.Select(entry => entry.Place));
        Assert.All(entries, entry => Assert.Equal("Ж21", entry.ClassName));

        using var pdf = Read(DiplomasPdf.Create(entries, DiplomaLayout.Default));
        Assert.Equal(3, pdf.PageCount);
        Assert.All(pdf.Pages.OfType<PdfSharp.Pdf.PdfPage>(), page =>
        {
            Assert.Equal(595.28, page.Width.Point, precision: 2);
            Assert.Equal(841.89, page.Height.Point, precision: 2);
            Assert.Single(page.Contents.Elements);
        });
    }

    [Fact]
    public void RelayDiplomasUseTheTeamRosterOrItsNameWithoutTheBib()
    {
        RelayMember[] members = [new(1, 10, "Коваль", "Ірина"), new(2, 11, "Ємець", "Ольга")];
        var team = new RelayTeam(1, 32, "Компас", 1, "Ж21", members);
        var legs = members.Select(member => new RelayLegResult(member.Leg, null, member, null, null, null,
            null, null, "OK", false)).ToArray();
        var stage = StageResultsReport.From(new RelaySnapshot(Competition(), [],
            [new(team, legs, TimeSpan.FromMinutes(34), "OK")], false));

        var entries = DiplomaResults.ForStage(stage, AwardsGroupOrder.Default, onePerTeam: false);
        Assert.Equal(["Коваль Ірина", "Ємець Ольга"], entries.Select(entry => entry.ParticipantName));
        Assert.All(entries, entry => Assert.Equal("Компас", entry.TeamName));
        Assert.Equal(new DiplomaEntry("", "Компас", "Ж21", 1),
            Assert.Single(DiplomaResults.ForStage(stage, AwardsGroupOrder.Default, onePerTeam: true)));
    }

    [Fact]
    public void OverallAndClubDiplomasFollowAwardPlacesEvenAtZeroPoints()
    {
        var overall = new OverallResultsSnapshot(Competition(), ResultScoring.ThousandPoints, false, [],
            [new("Ж21", [new("Коваль Ірина", "Компас", [], 2, 2000, 1), new("Ємець Ольга", "", [], 1, 0, 2),
                new("Гнатюк Анна", "", [], 0, null)])]);
        Assert.Equal(["Коваль Ірина", "Ємець Ольга"],
            DiplomaResults.ForOverall(OverallResultsReport.From(overall), AwardsGroupOrder.Default).Select(entry => entry.ParticipantName));

        var stage = new StageResultsReport("Результати", "", false, false, [])
        {
            ShowTeamResults = true,
            TeamGroups = [new("5–9 класи", [new(3, "Компас", 30), new(3, "Нуль балів", 0), new(4, "Четверті", 10)])]
        };
        var entries = DiplomaResults.ForClubs(stage, AwardsGroupOrder.Default);
        Assert.Equal(["Компас", "Нуль балів"], entries.Select(entry => entry.TeamName));
        Assert.All(entries, entry => Assert.Equal(3, entry.Place));
        using var pdf = Read(DiplomasPdf.Create(entries, DiplomaLayout.Default));
        Assert.Equal(2, pdf.PageCount);
    }

    [Fact]
    public async Task ImportsPartialIofReportsLayoutWithBottomAnchors()
    {
        await using var input = new MemoryStream(Encoding.UTF8.GetBytes("""
            {
              "event": { "name": "Весняний старт" },
              "diplomas": {
                "page": { "width": 297, "height": 210 },
                "color": "#124",
                "teamMode": "team",
                "fields": { "participantName": { "x": 20, "y": 90, "align": "right", "height": 9 } }
              }
            }
            """));
        var layout = await DiplomaLayout.ReadAsync(input);
        Assert.Equal(90, layout.ParticipantName.Y);
        Assert.Equal("right", layout.ParticipantName.Align);
        Assert.Equal(DiplomaLayout.Default.Place, layout.Place);
        Assert.True(layout.OnePerTeam);
        using var pdf = Read(DiplomasPdf.Create([new("Коваль Ірина", "Компас", "Ж21", 1)], layout));
        Assert.Equal(841.89, pdf.Pages[0].Width.Point, precision: 2);
        Assert.Equal(595.28, pdf.Pages[0].Height.Point, precision: 2);
    }

    [Theory]
    [InlineData("""{"diplomas":{"fields":{"className":{"y":500}}}}""")]
    [InlineData("""{"diplomas":{"fields":{"unknown":{}}}}""")]
    [InlineData("""{"diplomas":{"fields":{"place":{"fontWeight":"bold"}}}}""")]
    public async Task RejectsInvalidCoordinatesAndFields(string json)
    {
        await using var input = new MemoryStream(Encoding.UTF8.GetBytes(json));
        await Assert.ThrowsAsync<InvalidDataException>(() => DiplomaLayout.ReadAsync(input));
    }

    [Fact]
    public void PreviewMovesAndHidesTheSameFieldUsedByThePdf()
    {
        var entry = new DiplomaEntry("Коваль Ірина", "Компас", "Ж21", 1);
        var layout = DiplomaLayout.Default with
        {
            ClassName = DiplomaLayout.Default.ClassName with { Enabled = false },
            Place = DiplomaLayout.Default.Place with { Enabled = false }
        };
        var moved = layout with { ParticipantName = layout.ParticipantName with { Y = 114 } };
        var before = FirstInkRow(layout);
        var after = FirstInkRow(moved);
        Assert.InRange(after - before, 140, 143); // 30 mm on a 1400 px preview of a 297 mm page.
        var hidden = moved with { ParticipantName = moved.ParticipantName with { Enabled = false } };
        Assert.Equal(-1, FirstInkRow(hidden));
        using var pdf = Read(DiplomasPdf.Create([entry], hidden));
        Assert.Empty(pdf.Pages[0].Resources.Elements.GetDictionary("/Font")?.Elements.Keys ?? []);

        int FirstInkRow(DiplomaLayout template)
        {
            using var image = SKBitmap.Decode(DiplomasPdf.CreatePreview(entry, template, background: null));
            var pixels = image.Pixels;
            var first = Array.FindIndex(pixels, color => color.Red < 150);
            return first < 0 ? -1 : first / image.Width;
        }
    }

    [Fact]
    public async Task IndexedPngBackgroundExportsAndTruncatedPngIsRejected()
    {
        // A one-bit palette PNG with a transparent color. PDFsharp cannot import it directly.
        var indexed = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAUAAAAFAQMAAAC3obSmAAAABlBMVEXc7/o7a6j1/lCRAAAAAnRSTlP/AOW3MEoAAAAMSURBVHicY2hggAIABIoAgYrWv6wAAAAASUVORK5CYII=");
        using var input = new MemoryStream(indexed);
        var background = await DiplomaBackground.ReadAsync(input);
        var entry = new DiplomaEntry("Коваль Ірина", "Компас", "Ж21", 1);
        using var pdf = Read(DiplomasPdf.Create([entry], DiplomaLayout.Default, background));
        Assert.Single(pdf.Pages[0].Resources.Elements.GetDictionary("/XObject")!.Elements.Keys);

        using var truncated = new MemoryStream(indexed[..65]);
        await Assert.ThrowsAsync<InvalidDataException>(() => DiplomaBackground.ReadAsync(truncated));
    }

    [AvaloniaFact]
    public async Task ResultsMenuOpensDiplomaExportUsingTheSavedAwardsOrder()
    {
        var folder = Directory.CreateTempSubdirectory("punchdesk-diplomas-test-");
        var path = Path.Combine(folder.FullName, "event.db");
        var store = new EventStore(path);
        var race = store.AddCompetition("Весняний старт", Competition().Date);
        var course = store.AddCourse(race, "Дистанція", "31");
        store.AddClass(race, "Ж18", course);
        store.AddClass(race, "Ж21", course);
        store.AddParticipants(race,
        [
            new ParticipantRow { FamilyName = "Коваль", GivenName = "Ірина", ClassName = "Ж18", Chip = "801" },
            new ParticipantRow { FamilyName = "Ой", GivenName = "Ян", ClassName = "Ж21", Chip = "802" }
        ]);
        var start = new DateTimeOffset(2027, 4, 17, 10, 0, 0, TimeSpan.Zero);
        foreach (var chip in new[] { 801, 802 })
            store.AddReadout(race, new CardReadoutInput(chip, start.AddMinutes(12), start, start.AddMinutes(10),
                [new(31, start.AddMinutes(5))]));
        store.SaveAwardsGroupOrder(race, new AwardsGroupOrder(["Ж21"], []));
        // Only the name in Ж21 fits this single-line field, so a successful preview checks the first group.
        var layout = DiplomaLayout.Default with { ParticipantName = new(16, 9, 25, 20) };
        store.SaveDiplomaSettings(race, new DiplomaSettings(layout));
        var window = new MainWindow(store);
        window.Show();
        try
        {
            if (NativeMenu.GetMenu(window) is { } menu)
            {
                var results = Assert.Single(menu.Items.OfType<NativeMenuItem>(), item => item.Header == "Результати");
                var command = Assert.Single(results.Menu!.Items.OfType<NativeMenuItem>(), item => item.Header == "Дипломи PDF…");
                Assert.True(command.IsEnabled);
                ((INativeMenuItemExporterEventsImplBridge)command).RaiseClicked();
            }
            else
            {
                var command = window.FindControl<MenuItem>("ExportDiplomasMenu")!;
                Assert.True(command.IsEnabled);
                command.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!window.OwnedWindows.OfType<DiplomaExportDialog>().Any())
                await Task.Delay(10, timeout.Token);
            var dialog = Assert.Single(window.OwnedWindows.OfType<DiplomaExportDialog>());
            Assert.Equal("Результати змагання", dialog.FindControl<ComboBox>("ResultSource")!.SelectedItem);
            var preview = dialog.FindControl<Image>("DiplomaPreview")!;
            var status = dialog.FindControl<TextBlock>("PreviewStatus")!;
            while (string.IsNullOrEmpty(status.Text))
                await Task.Delay(10, timeout.Token);
            Assert.Equal("Перший диплом вибраного заліку.", status.Text);
            Assert.NotNull(preview.Source);
            var originalPreview = preview.Source;
            var selector = dialog.FindControl<ComboBox>("FieldSelector")!;
            var x = dialog.FindControl<TextBox>("FieldX")!;
            x.Text = "25,5";
            while (ReferenceEquals(originalPreview, preview.Source) || preview.Source is null)
                await Task.Delay(10, timeout.Token);
            selector.SelectedIndex = 3;
            dialog.FindControl<CheckBox>("FieldEnabled")!.IsChecked = false;
            var save = dialog.FindControl<Button>("SaveLayoutButton")!;
            Assert.True(save.IsEnabled);
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            while (dialog.FindControl<Grid>("Form")!.IsEnabled == false)
                await Task.Delay(10, timeout.Token);

            var saved = new EventStore(path).GetDiplomaSettings(Competition().Id);
            Assert.Equal(25.5, saved.Layout.ParticipantName.X);
            Assert.False(saved.Layout.Place.Enabled);
            Assert.Equal(DiplomaLayout.Default.TeamName, saved.Layout.TeamName);
            dialog.Close();
        }
        finally
        {
            window.Close();
            folder.Delete(recursive: true);
        }
    }

    private static Competition Competition() => new(1, "Весняний старт", new DateOnly(2027, 4, 17));

    private static PdfSharp.Pdf.PdfDocument Read(byte[] bytes) =>
        PdfReader.Open(new MemoryStream(bytes), PdfDocumentOpenMode.Import);
}
