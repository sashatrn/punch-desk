using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PdfSharp.Pdf.IO;
using PunchDesk.Data;
using PunchDesk.Reports;
using PunchDesk.Views;
using Xunit;

namespace PunchDesk.Tests;

public sealed class AwardsProtocolTests
{
    [Fact]
    public void StageAwardsRespectPlaceTiesAndIndependentGroupAndClubOrders()
    {
        var report = new StageResultsReport("Весняний старт", "17.04.2027", false, false,
        [
            new("Ж21", [Row(1, "Коваль Ірина"), Row(2, "Литвин Оля"), Row(3, "Кулик Анна"),
                Row(3, "Савчук Марія"), Row(5, "П’яте місце"), Row(null, "Без місця")]),
            new("Ж18", [Row(2, "Друге місце")]),
            new("Ч21", [Row(1, "Синиця Олег")]),
            new("Ч18", [Row(null, "Дискваліфіковано")]),
            new("Ж40", [Row(1, "Клим Надія")])
        ])
        {
            ShowTeamResults = true,
            TeamGroups =
            [
                new("5–9 класи", [new(1, "Компас", 100), new(4, "Поза нагородами", 30)]),
                new("9–12 класи", [new(3, "Промінь", 40), new(3, "Азимут", 40)]),
                new("Інші", [new(5, "Поза нагородами", 10)])
            ]
        };
        var order = new AwardsGroupOrder([" ч21 ", "ж18"], ["9–12 класи"]);
        var awards = AwardsProtocol.ForStage(report, order);
        Assert.Equal(["Ч21", "Ж18", "Ж21", "Ж40"], awards.Groups.Select(group => group.Name));
        Assert.Equal([1, 2, 3, 3], awards.Groups[2].Rows.Select(row => row.Place));
        Assert.Equal(["9–12 класи", "5–9 класи"], awards.TeamGroups.Select(group => group.Name));
        Assert.Equal(["Промінь", "Азимут"], awards.TeamGroups[0].Teams.Select(team => team.Name));
        Assert.Equal("Компас", Assert.Single(awards.TeamGroups[1].Teams).Name);
        Assert.Equal(6, report.Groups[0].Rows.Count);
        Assert.Equal(awards.Groups.SelectMany(group => group.Rows.Select(row => (group.Name, row.Name, row.Place))),
            DiplomaResults.ForStage(report, order, onePerTeam: false)
                .Select(entry => (entry.ClassName, entry.ParticipantName, (int?)entry.Place)));
        Assert.Equal(awards.TeamGroups.SelectMany(group => group.Teams.Select(team => (group.Name, team.Name, team.Place))),
            DiplomaResults.ForClubs(report, order).Select(entry => (entry.ClassName, entry.TeamName, entry.Place)));

        using var pdf = Read(ResultsPdf.CreateAwards(report, order));
        Assert.Contains("Нагородний", pdf.Info.Subject);
        Assert.True(pdf.PageCount > 0);

        static StageResultsReport.Row Row(int? place, string name) => new(place, name, "Компас", null, "26:40", null, "OK");
    }

    [Fact]
    public void OverallAwardsKeepTheSameGroupOrderAndOmitUnrankedRows()
    {
        var report = new OverallResultsReport("Два дні", false, false, "Сума часу", "Сума часу", ["День 1", "День 2"],
        [
            new("Ж18", [Row(1, "Ірина"), Row(4, "Анна")]),
            new("Без призерів", [Row(null, "Олег")]),
            new("Ч21", [Row(3, "Євген"), Row(3, "Іван")])
        ]);
        var order = new AwardsGroupOrder(["Ч21"], []);
        var awards = AwardsProtocol.ForOverall(report, order);
        Assert.Equal(["Ч21", "Ж18"], awards.Groups.Select(group => group.Name));
        Assert.Equal(["Євген", "Іван"], awards.Groups[0].Rows.Select(row => row.Name));
        Assert.Equal("Ірина", Assert.Single(awards.Groups[1].Rows).Name);
        Assert.Equal(awards.Groups.SelectMany(group => group.Rows.Select(row => (group.Name, row.Name, row.Place))),
            DiplomaResults.ForOverall(report, order).Select(entry => (entry.ClassName, entry.ParticipantName, (int?)entry.Place)));

        using var pdf = Read(OverallResultsPdf.CreateAwards(report, order));
        Assert.Contains("Нагородний", pdf.Info.Subject);
        Assert.True(pdf.Pages[0].Width > pdf.Pages[0].Height);

        static OverallResultsReport.Row Row(int? place, string name) =>
            new(place, name, "Компас", [new("35:30", null), new("51:30", null)], "1:27:00", "OK");
    }

    [AvaloniaFact]
    public async Task ResultsMenuEditsAndReopensTheAwardGroupOrderBeforeAnyReadouts()
    {
        var folder = Directory.CreateTempSubdirectory("punchdesk-awards-test-");
        var path = Path.Combine(folder.FullName, "event.db");
        var store = new EventStore(path);
        var eventId = store.AddCompetition("Весняний старт", new DateOnly(2027, 4, 17));
        store.AddCourse(eventId, "Дистанція", "31 41");
        var course = Assert.Single(store.GetCourses(eventId));
        store.AddClass(eventId, "Ж18", course.Id);
        store.AddClass(eventId, "Ж21", course.Id);
        store.SetResultScoring(eventId, ResultScoring.SideBySide, TeamScoring.SideBySide);
        var window = new MainWindow(store);
        window.Show();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var dialog = await Open();
            Assert.Equal(14, dialog.FindControl<TabItem>("GroupTab")!.FontSize);
            Assert.True(dialog.FindControl<TabItem>("ClubTab")!.IsVisible);
            Assert.Equal(["5–9 класи", "9–12 класи"], dialog.FindControl<ItemsControl>("ClubOrder")!.Items.Cast<string>());
            var groups = dialog.FindControl<ItemsControl>("GroupOrder")!;
            Assert.Equal(["Ж18", "Ж21"], groups.Items.Cast<string>());
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var line = dialog.FindControl<Border>("GroupInsertionLine")!;
            DragBefore(dialog, groups, line, "Ж21", "Ж18");
            Assert.Equal(["Ж21", "Ж18"], groups.Items.Cast<string>());
            var save = dialog.FindControl<Button>("SaveOrderButton")!;
            Assert.True(save.IsEnabled);
            Click(save);
            while (dialog.FindControl<Grid>("Form")!.IsEnabled == false)
                await Task.Delay(10, timeout.Token);
            Assert.Equal(["Ж21", "Ж18"], new EventStore(path).GetAwardsGroupOrder(eventId).Groups);
            dialog.Close();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

            store.AddClass(eventId, "Ж16", course.Id);
            dialog = await Open();
            groups = dialog.FindControl<ItemsControl>("GroupOrder")!;
            Assert.Equal(["Ж21", "Ж18", "Ж16"], groups.Items.Cast<string>());
            Click(dialog.FindControl<Button>("ResetOrderButton")!);
            Assert.Equal(["Ж16", "Ж18", "Ж21"], groups.Items.Cast<string>());
            dialog.Close();
        }
        finally
        {
            window.Close();
            folder.Delete(recursive: true);
        }

        async Task<AwardsProtocolDialog> Open()
        {
            if (NativeMenu.GetMenu(window) is { } menu)
            {
                var results = Assert.Single(menu.Items.OfType<NativeMenuItem>(), item => item.Header == "Результати");
                var item = Assert.Single(results.Menu!.Items.OfType<NativeMenuItem>(), item => item.Header == "Нагородний протокол PDF…");
                Assert.True(item.IsEnabled);
                ((INativeMenuItemExporterEventsImplBridge)item).RaiseClicked();
            }
            else
            {
                var item = window.FindControl<MenuItem>("ExportAwardsMenu")!;
                Assert.True(item.IsEnabled);
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            }
            while (!window.OwnedWindows.OfType<AwardsProtocolDialog>().Any())
                await Task.Delay(10, timeout.Token);
            return Assert.Single(window.OwnedWindows.OfType<AwardsProtocolDialog>());
        }

        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    [AvaloniaFact]
    public async Task AwardsClubTabCanBeReorderedIndependently()
    {
        var folder = Directory.CreateTempSubdirectory("punchdesk-awards-club-test-");
        var store = new EventStore(Path.Combine(folder.FullName, "event.db"));
        var eventId = store.AddCompetition("Весняний старт", new DateOnly(2027, 4, 17));
        var dialog = new AwardsProtocolDialog(store, eventId, () => folder,
            [new("Етап", "awards.pdf", _ => [], IncludesClubs: true)],
            new AwardsGroupOrder(["Ж18", "Ж21"], ["5–9 класи", "9–12 класи"]), AwardsGroupOrder.Default);
        dialog.Show();
        try
        {
            var tabs = dialog.FindControl<TabControl>("OrderSection")!;
            tabs.SelectedIndex = 1;
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var clubs = dialog.FindControl<ItemsControl>("ClubOrder")!;
            DragBefore(dialog, clubs, dialog.FindControl<Border>("ClubInsertionLine")!, "9–12 класи", "5–9 класи");
            Assert.Equal(["9–12 класи", "5–9 класи"], clubs.Items.Cast<string>());
            Assert.Equal(["Ж18", "Ж21"], dialog.FindControl<ItemsControl>("GroupOrder")!.Items.Cast<string>());
        }
        finally
        {
            dialog.Close();
            folder.Delete(recursive: true);
        }
    }

    private static void DragBefore(Window dialog, ItemsControl items, Border line, string fromName, string toName)
    {
        var handles = items.GetVisualDescendants().OfType<Border>().Where(border => border.Name == "GroupDragHandle").ToArray();
        var source = Assert.Single(handles, border => Equals(border.DataContext, fromName));
        var target = Assert.Single(handles, border => Equals(border.DataContext, toName));
        var from = source.TranslatePoint(new Rect(source.Bounds.Size).Center, dialog)!.Value;
        var to = target.TranslatePoint(new Point(target.Bounds.Width / 2, 2), dialog)!.Value;
        dialog.MouseDown(from, MouseButton.Left);
        dialog.MouseMove(to, RawInputModifiers.LeftMouseButton);
        Assert.True(line.IsVisible);
        dialog.MouseUp(to, MouseButton.Left);
        Assert.False(line.IsVisible);
    }

    private static PdfSharp.Pdf.PdfDocument Read(byte[] bytes) => PdfReader.Open(new MemoryStream(bytes), PdfDocumentOpenMode.Import);
}
