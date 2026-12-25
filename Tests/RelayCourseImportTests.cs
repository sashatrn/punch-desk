using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PdfSharp.Pdf.IO;
using PunchDesk.Data;
using PunchDesk.Reports;
using PunchDesk.Views;
using Xunit;

namespace PunchDesk.Tests;

public sealed partial class RelayTests
{
    private const string ForkedXml = """
        <CourseData xmlns="http://www.orienteering.org/datastandard/3.0" iofVersion="3.0">
          <RaceCourseData>
            <Course><Name>Ж 9_A</Name><CourseFamily>Ж 9</CourseFamily><Length>1200</Length>
              <CourseControl><Control>31</Control></CourseControl><CourseControl><Control>40</Control></CourseControl>
            </Course>
            <Course><Name>Ж 9_B</Name><CourseFamily>Ж 9</CourseFamily><Length>1250</Length>
              <CourseControl><Control>32</Control></CourseControl><CourseControl><Control>40</Control></CourseControl>
            </Course>
            <TeamCourseAssignment><BibNumber>1</BibNumber>
              <TeamMemberCourseAssignment><Leg>2</Leg><CourseName>Ж 9_B</CourseName><CourseFamily>Ж 9</CourseFamily></TeamMemberCourseAssignment>
              <TeamMemberCourseAssignment><Leg>1</Leg><CourseName>Ж 9_A</CourseName><CourseFamily>Ж 9</CourseFamily></TeamMemberCourseAssignment>
            </TeamCourseAssignment>
            <TeamCourseAssignment><BibNumber>2</BibNumber>
              <TeamMemberCourseAssignment><Leg>1</Leg><CourseName>Ж 9_B</CourseName></TeamMemberCourseAssignment>
              <TeamMemberCourseAssignment><Leg>2</Leg><CourseName>Ж 9_A</CourseName></TeamMemberCourseAssignment>
            </TeamCourseAssignment>
          </RaceCourseData>
        </CourseData>
        """;

    [AvaloniaFact]
    public async Task RelayCoursePreviewImportsReservationsAndMatchesTeamsRegisteredLater()
    {
        var store = Open();
        var race = store.AddCompetition("Розсіювання", Date, CompetitionFormat.Relay);
        var competition = Assert.Single(store.GetCompetitions());
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(ForkedXml));
        var file = await IofCourseImport.ReadAsync(stream);
        Assert.Empty(file.RelayAssignmentErrors);
        Assert.Equal(new[] { "Ж 9_A", "Ж 9_B" }, file.RelayAssignments[0].Legs.Select(course => course.Name));

        var import = new CourseImportDialog(store, competition, "relay.xml", file);
        import.Show();
        var preview = import.FindControl<DataGrid>("RelayAssignmentsPreview")!;
        Assert.All(preview.ItemsSource!.OfType<RelayCourseImportRow>(), row => Assert.Equal("Зарезервувати номер", row.Status));
        Assert.Equal(2, preview.ItemsSource!.OfType<RelayCourseImportRow>().Count());
        var save = import.FindControl<Button>("ImportButton")!;
        Assert.True(save.IsEnabled);
        save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.False(import.IsVisible);

        Assert.Empty(store.GetRelayTeams(race));
        var group = Assert.Single(store.GetRelayGroups(race));
        Assert.Equal("Ж 9", group.Name);
        Assert.Equal(2, group.LegCount);
        store.SaveRelayGroup(race, group.Id, new TimeOnly(10, 0), group.CourseIds);
        var byName = store.GetCourses(race).ToDictionary(course => course.Name);
        var reservations = store.GetRelayCourseReservations(race);
        Assert.Equal(new[] { byName["Ж 9_A"].Id, byName["Ж 9_B"].Id }, reservations[0].CourseIds);

        var entrants = Enumerable.Range(0, 4).Select(index => new ParticipantRow
        {
            FamilyName = "Лисенко", GivenName = $"Учасник {index + 1}", Chip = (8101 + index).ToString(),
            ImportTeamNumber = (index / 2 + 1).ToString(), ImportTeamName = $"Команда {index / 2 + 1}",
            ImportRelayLeg = (index % 2 + 1).ToString()
        }).ToArray();
        var roster = store.PreviewRelayImport(race, entrants);
        Assert.All(entrants, row => Assert.Empty(row.Error));
        store.ImportRelayParticipants(race, entrants, roster);
        var start = TeamRogaineResults.ResolveStart(Date, new TimeOnly(10, 0))!.Value;
        var finish = start.AddMinutes(20);
        store.AddReadout(race, new CardReadoutInput(8101, finish, null, start.AddMinutes(10), [new(31, start.AddMinutes(4)), new(40, start.AddMinutes(8))]));
        store.AddReadout(race, new CardReadoutInput(8102, finish, null, finish, [new(32, start.AddMinutes(13)), new(40, start.AddMinutes(18))]));
        store.AddReadout(race, new CardReadoutInput(8103, finish, null, start.AddMinutes(10), [new(31, start.AddMinutes(4)), new(40, start.AddMinutes(8))]));
        var snapshot = store.GetRelaySnapshot(race)!;
        Assert.Equal("OK", snapshot.Teams[0].Status);
        Assert.Contains("32", snapshot.Teams[1].Status);
        Assert.Equal(byName["Ж 9_B"].Id, Assert.Single(store.GetReadouts(race), row => row.Chip == 8103).CourseId);

        var repeat = new CourseImportDialog(store, competition, "relay.xml", file);
        repeat.Show();
        Assert.All(repeat.FindControl<DataGrid>("RelayAssignmentsPreview")!.ItemsSource!.OfType<RelayCourseImportRow>(),
            row => Assert.Equal("Уже імпортовано", row.Status));
        repeat.FindControl<Button>("ImportButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.False(repeat.IsVisible);
        Assert.Equal(2, store.GetCourses(race).Count);

        var changed = new RelayCourseImportTeam(1, new RelayCourseImportGroup(group.Id, group.Name), ["Ж 9_B", "Ж 9_A"]);
        Assert.Throws<RegistrationException>(() => store.ImportCourses(race, [new("Нова", [new CourseControl("55", 55)])],
            relay: new RelayCourseImportPlan([changed])));
        Assert.Equal(2, store.GetCourses(race).Count);
        Assert.Equal(byName["Ж 9_A"].Id, store.GetRelayCourseReservations(race)[0].CourseIds[0]);

        var pdf = RelayMapListPdf.Create(competition, store.GetRelayGroups(race), reservations, store.GetCourses(race));
        using var mapList = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        Assert.Equal(1, mapList.PageCount);
    }

    [Fact]
    public async Task RelayParserReportsBrokenCourseReferencesAndDuplicateBibNumbers()
    {
        var xml = ForkedXml.Replace("<BibNumber>2</BibNumber>", "<BibNumber>1</BibNumber>", StringComparison.Ordinal);
        using var duplicate = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        var file = await IofCourseImport.ReadAsync(duplicate);
        Assert.Contains(file.RelayAssignmentErrors, error => error.Contains("кілька разів"));

        xml = ForkedXml.Replace("<CourseName>Ж 9_B</CourseName>", "<CourseName>Невідома</CourseName>", StringComparison.Ordinal);
        using var unknown = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        file = await IofCourseImport.ReadAsync(unknown);
        Assert.Contains(file.RelayAssignmentErrors, error => error.Contains("Невідома"));
        Assert.Equal(2, file.Courses.Count);
    }

    [AvaloniaFact]
    public void CoursesGridShowsGroupsAndSortedTeamNumbersUsingEachRelayVariant()
    {
        var store = Open();
        var race = store.AddCompetition("Розсіювання", Date, CompetitionFormat.Relay);
        var open = new RelayCourseImportGroup(null, "Відкрита");
        var juniors = new RelayCourseImportGroup(null, "Юніори");
        var courses = new[] { "Основна", "Варіант", "Вільна" }
            .Select(name => new CourseImportChange(name, [new CourseControl("31", 31)])).ToArray();
        store.ImportCourses(race, courses, relay: new RelayCourseImportPlan([
            new(1, open, ["Основна", "Варіант"]),
            new(2, open, ["Варіант", "Основна"]),
            new(3, juniors, ["Основна", "Варіант"]),
            new(10, open, ["Варіант", "Варіант"])
        ]));
        var openId = store.GetRelayGroups(race).Single(group => group.Name == open.Name).Id;
        store.SaveRelayTeam(race, null, 2, "Команда 2", openId, new Dictionary<int, long>());
        Assert.Equal(2, Assert.Single(store.GetRelayTeams(race)).Number);

        var window = new MainWindow(store);
        window.Show();
        try
        {
            window.FindControl<Button>("CoursesNav")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var grid = window.FindControl<DataGrid>("CoursesGrid")!;
            Assert.True(grid.IsVisible);
            var groups = grid.Columns.Single(column => Equals(column.ColumnKey, "groups"));
            var teams = grid.Columns.Single(column => Equals(column.ColumnKey, "relay-team-numbers"));
            Assert.True(teams.IsVisible);
            Assert.Equal(groups.DisplayIndex + 1, teams.DisplayIndex);
            Assert.Equal("№ команди", teams.Header);
            var rows = grid.ItemsSource!.Cast<CourseListRow>().ToDictionary(row => row.Course.Name);
            Assert.Equal("Відкрита, Юніори", rows["Основна"].Groups);
            Assert.Equal("Відкрита, Юніори", rows["Варіант"].Groups);
            Assert.Equal("—", rows["Вільна"].Groups);
            Assert.Equal("1, 2, 3", rows["Основна"].TeamNumbersText);
            Assert.Equal("1, 2, 3, 10", rows["Варіант"].TeamNumbersText);
            Assert.Equal("—", rows["Вільна"].TeamNumbersText);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void CoursesGridHidesTeamNumbersWithoutRelayAssignments(bool isRelay)
    {
        var store = Open();
        var format = isRelay ? CompetitionFormat.Relay : CompetitionFormat.Classic;
        var race = store.AddCompetition("Змагання", Date, format);
        store.AddCourse(race, "Основна", "31");

        var window = new MainWindow(store);
        var grid = window.FindControl<DataGrid>("CoursesGrid")!;
        var teams = grid.Columns.Single(column => Equals(column.ColumnKey, "relay-team-numbers"));
        Assert.False(teams.IsVisible);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClassGridShowsReservedNumberRangesAndEditorShowsCountsWhenRelayAssignmentsExist(bool hasForking)
    {
        var store = Open();
        var race = store.AddCompetition("Естафета", Date, CompetitionFormat.Relay);
        var mainCourse = store.AddCourse(race, "Основна", "31");
        var shared = store.AddClass(race, "Без розсіювання", mainCourse);
        if (hasForking)
        {
            var group = new RelayCourseImportGroup(null, "Відкрита");
            store.ImportCourses(race, [new("Варіант", [new CourseControl("32", 32)])], relay: new RelayCourseImportPlan([
                new(12, group, ["Варіант", "Основна"]), new(1, group, ["Основна", "Варіант"]),
                new(7, group, ["Варіант", "Варіант"]), new(2, group, ["Варіант", "Основна"]),
                new(8, group, ["Основна", "Варіант"]), new(3, group, ["Варіант", "Варіант"])
            ]));
            var groupId = store.GetRelayGroups(race).Single(row => row.Name == group.Name).Id;
            store.SaveRelayTeam(race, null, 2, "Команда 2", groupId, new Dictionary<int, long>());
        }

        var window = new MainWindow(store);
        window.Show();
        try
        {
            window.FindControl<Button>("ClassesNav")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var grid = window.FindControl<DataGrid>("ClassesGrid")!;
            Assert.True(grid.IsVisible);
            Assert.Equal(!hasForking, grid.Columns.Single(column => Equals(column.ColumnKey, "course")).IsVisible);
            Assert.Equal(hasForking, grid.Columns.Single(column => Equals(column.ColumnKey, "relay-variants")).IsVisible);
            var reservedColumn = grid.Columns.Single(column => Equals(column.ColumnKey, "relay-reserved-numbers"));
            Assert.Equal(hasForking, reservedColumn.IsVisible);
            Assert.Equal("Зарезервовані № команд", reservedColumn.Header);
            var rows = grid.ItemsSource!.Cast<ClassListRow>().ToArray();
            var plain = Assert.Single(rows, row => row.Group.Id == shared);
            Assert.Equal(0, plain.RelayVariantCount);
            Assert.Equal("—", plain.ReservedRelayNumbersText);
            grid.SelectedItem = plain;
            var edit = window.FindControl<Button>("EditClassButton")!;
            edit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var plainDialog = Assert.Single(window.OwnedWindows.OfType<RaceClassDialog>());
            Assert.True(plainDialog.FindControl<ComboBox>("CourseInput")!.IsEffectivelyVisible);
            Assert.False(plainDialog.FindControl<TextBlock>("RelayAssignmentSummary")!.IsVisible);
            plainDialog.Close(false);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

            if (hasForking)
            {
                var forked = Assert.Single(rows, row => row.Group.Name == "Відкрита");
                Assert.Equal(2, forked.RelayVariantCount);
                Assert.Equal("1–3, 7–8, 12", forked.ReservedRelayNumbersText);
                grid.SelectedItem = forked;
                edit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var dialog = Assert.Single(window.OwnedWindows.OfType<RaceClassDialog>());
                Assert.False(dialog.FindControl<ComboBox>("CourseInput")!.IsEffectivelyVisible);
                var summary = dialog.FindControl<TextBlock>("RelayAssignmentSummary")!;
                Assert.True(summary.IsVisible);
                Assert.Equal("Варіантів · 2\nЗарезервованих № команд · 6", summary.Text);

                dialog.FindControl<TextBox>("NameInput")!.Text = "Оновлена";
                dialog.FindControl<Button>("SaveButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.False(dialog.IsVisible);
                var saved = Assert.Single(store.GetClasses(race), row => row.Id == forked.Group.Id);
                Assert.Equal("Оновлена", saved.Name);
                Assert.Equal(forked.Group.CourseId, saved.CourseId);
                Assert.Equal(new[] { 1, 2, 3, 7, 8, 12 }, store.GetRelayCourseReservations(race).Select(row => row.Bib));
            }
        }
        finally
        {
            window.Close();
        }
    }
}
