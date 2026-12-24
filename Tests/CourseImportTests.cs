using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;
using PunchDesk.Reports;
using PunchDesk.Views;
using Xunit;

namespace PunchDesk.Tests;

public sealed class CourseImportTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("punchdesk-course-import-");

    [Fact]
    public async Task ReadsCourseDataInOrderAndUsesCourseAndRaceControlTypes()
    {
        const string xml = """
            <iof:CourseData xmlns:iof="http://www.orienteering.org/datastandard/3.0" iofVersion="3.0">
              <iof:Event><iof:Name>Кубок</iof:Name></iof:Event>
              <iof:RaceCourseData raceNumber="2">
                <iof:Control type="Start"><iof:Id>S1</iof:Id></iof:Control>
                <iof:Control type="CrossingPoint"><iof:Id>81</iof:Id></iof:Control>
                <iof:Control type="Finish"><iof:Id>99</iof:Id></iof:Control>
                <iof:Course>
                  <iof:Name> Довга </iof:Name>
                  <iof:Length>4400.25</iof:Length>
                  <iof:CourseControl><iof:Control>S1</iof:Control></iof:CourseControl>
                  <iof:CourseControl><iof:Control>031</iof:Control></iof:CourseControl>
                  <iof:CourseControl><iof:Control>81</iof:Control></iof:CourseControl>
                  <iof:CourseControl type="Control"><iof:Control>99</iof:Control></iof:CourseControl>
                  <iof:CourseControl><iof:Control>31</iof:Control></iof:CourseControl>
                  <iof:CourseControl type="EndOfMarkedRoute"><iof:Control>M1</iof:Control></iof:CourseControl>
                  <iof:CourseControl><iof:Control>99</iof:Control></iof:CourseControl>
                </iof:Course>
                <iof:ClassCourseAssignment><iof:ClassName>Ж21</iof:ClassName><iof:CourseName>Довга</iof:CourseName></iof:ClassCourseAssignment>
              </iof:RaceCourseData>
              <iof:RaceCourseData raceNumber="3">
                <iof:Course>
                  <iof:Name>Довга</iof:Name>
                  <iof:CourseControl type="Start"><iof:Control>S1</iof:Control></iof:CourseControl>
                  <iof:CourseControl><iof:Control>81</iof:Control></iof:CourseControl>
                  <iof:CourseControl type="Finish"><iof:Control>F1</iof:Control></iof:CourseControl>
                </iof:Course>
              </iof:RaceCourseData>
            </iof:CourseData>
            """;
        var file = await Read(xml);
        Assert.True(file.HasClassAssignments);
        Assert.Equal([("Довга", "031 99 31", "2"), ("Довга", "81", "3")],
            file.Courses.Select(course => (course.Name, string.Join(' ', course.Points.Select(point => point.Name)), course.Race)));
        Assert.Equal(4400.25, file.Courses[0].LengthMeters);
        Assert.Null(file.Courses[1].LengthMeters);
    }

    [Theory]
    [InlineData("<CourseControl><Control>31</Control><Control>42</Control></CourseControl>", "Альтернативні КП")]
    [InlineData("<CourseControl randomOrder='1'><Control>31</Control></CourseControl>", "довільним порядком")]
    [InlineData("<CourseControl><Control>31</Control><Score>2</Score></CourseControl>", "балів за КП")]
    [InlineData("<CourseControl type='Finish'><Control>99</Control></CourseControl>", "жодного КП")]
    public async Task MarksCoursesThatCannotBeCheckedWithoutBlockingOtherCourses(string unsupported, string message)
    {
        var file = await Read(Wrap("""
            <Course><Name>Середня</Name><CourseControl><Control>31</Control></CourseControl></Course>
            """ + $"<Course><Name>Інша</Name>{unsupported}</Course>"));
        Assert.False(file.HasClassAssignments);
        var courses = file.Courses;
        Assert.Null(courses[0].Issue);
        Assert.Equal("31", Assert.Single(courses[0].Points).Name);
        Assert.Contains(message, courses[1].Issue);
        Assert.Empty(courses[1].Points);
    }

    [AvaloniaFact]
    public async Task ImportsRogaineScoresByStationCodeAndEditsThemOnTheControlPointsPage()
    {
        var store = OpenStore();
        var id = store.AddCompetition("Рогейн", new DateOnly(2027, 4, 17), isRogaine: true);
        store.AddCourse(id, "Попередня", "51");
        store.UpdateControlPoint(id, Assert.Single(store.GetControlPoints(id)), 0);
        var competition = Assert.Single(store.GetCompetitions());
        var file = await Read(Wrap("""
            <Course><Name>Рогейн</Name>
              <CourseControl randomOrder="true"><Control>41</Control></CourseControl>
              <CourseControl><Control>121</Control></CourseControl>
              <CourseControl><Control>7</Control></CourseControl>
              <CourseControl><Control>51</Control><Score>99</Score></CourseControl>
              <CourseControl><Control>81</Control><Score>17</Score></CourseControl>
            </Course>
            <Course><Name>Інша</Name><CourseControl><Control>41T</Control></CourseControl></Course>
            """), isRogaine: true);
        Assert.All(file.Courses, course => Assert.Null(course.Issue));

        var window = new MainWindow(store);
        window.Show();
        try
        {
            var preview = new CourseImportDialog(store, competition, "рогейн.xml", file);
            var pending = preview.ShowDialog<CourseImportResult?>(window);
            var mapping = Assert.Single(preview.FindControl<ItemsControl>("CodeMappings")!.ItemsSource!.Cast<ControlCodeMapping>());
            Assert.Equal(41, mapping.Code);
            Click(preview, "ImportButton");
            Assert.Equal(new CourseImportResult(2, 0), await pending);

            var scores = store.GetRogainePoints(id);
            Assert.Equal(4, scores[41]);
            Assert.Equal(12, scores[121]);
            Assert.Equal(0, scores[7]);
            Assert.Equal(0, scores[51]);
            Assert.Equal(17, scores[81]);

            Click(window, "ControlPointsNav");
            var grid = window.FindControl<DataGrid>("ControlPointsGrid")!;
            Assert.True(Assert.Single(grid.Columns, column => Equals(column.ColumnKey, "points")).IsVisible);
            var points = grid.ItemsSource!.Cast<ControlPoint>().ToArray();
            grid.SelectedItem = Assert.Single(points, point => point.Name == "41T");
            Click(window, "EditControlPointButton");
            var editor = Assert.Single(window.OwnedWindows.OfType<ControlPointDialog>());
            var input = editor.FindControl<TextBox>("PointsInput")!;
            Assert.Equal("4", input.Text);
            input.Text = "0";
            var save = Assert.Single(editor.GetVisualDescendants().OfType<Button>(), button => button.IsDefault);
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var shared = grid.ItemsSource!.Cast<ControlPoint>().Where(point => point.Code == 41).ToArray();
            Assert.Equal(2, shared.Length);
            Assert.All(shared, point => Assert.Equal(0, point.Points));

            store.ImportCourses(id, [new CourseImportChange("Повторний імпорт", [new CourseControl("41", 41)])]);
            Assert.Equal(0, store.GetRogainePoints(id)[41]);
        }
        finally
        {
            window.Close();
        }

        static void Click(Window window, string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    [Fact]
    public void ConflictingImportedRogainePointsRollBackTheImport()
    {
        var store = OpenStore();
        var race = store.AddCompetition("Рогейн", new DateOnly(2027, 4, 17), isRogaine: true);
        var error = Assert.Throws<RegistrationException>(() => store.ImportCourses(race,
        [
            new("Перша", [new CourseControl("41", 41) { Points = 4 }]),
            new("Друга", [new CourseControl("41", 41) { Points = 5 }])
        ]));
        Assert.Contains("різні бали", error.Message);
        Assert.Empty(store.GetCourses(race));
        Assert.Empty(store.GetRogainePoints(race));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ManualRogaineCoursesSeedPointsByCodeAndPreserveAssignedScores(bool isTeam)
    {
        var store = OpenStore();
        var race = store.AddCompetition("Рогейн", new DateOnly(2027, 4, 17),
            isTeam ? CompetitionFormat.TeamRogaine : CompetitionFormat.Rogaine);
        var course = store.AddCourse(race, "Дистанція", "41 121 7 41");
        Assert.Equal(new[] { (7, 0), (41, 4), (121, 12) },
            OpenStore().GetControlPoints(race).Select(point => (point.Code!.Value, point.Points!.Value)));

        store.UpdateControlPoint(race, Assert.Single(store.GetControlPoints(race), point => point.Code == 41), 0);
        store.UpdateCourse(race, course, "Дистанція", "41 121 7 57");
        store.CopyCourse(race, course, "Копія", "41 57 81");

        Assert.Equal(new[] { (7, 0), (41, 0), (57, 5), (81, 8), (121, 12) },
            OpenStore().GetRogainePoints(race).OrderBy(point => point.Key).Select(point => (point.Key, point.Value)));
    }

    [Fact]
    public void ReusingALegacyRogaineControlKeepsItsDefaultScore()
    {
        var store = OpenStore();
        var race = store.AddCompetition("Рогейн", new DateOnly(2027, 4, 17), isRogaine: true);
        store.AddCourse(race, "Стара дистанція", "41");
        using (var connection = new SqliteConnection($"Data Source={Path.Combine(_directory.FullName, "test.db")}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM rogaine_control_scores WHERE competition_id = $race AND station_code = 41";
            command.Parameters.AddWithValue("$race", race);
            command.ExecuteNonQuery();
        }

        store.AddCourse(race, "Нова дистанція", "41 121");
        var points = OpenStore().GetRogainePoints(race);
        Assert.Equal(1, points[41]);
        Assert.Equal(12, points[121]);
    }

    [Fact]
    public void PreservesSavedRogaineScoresWhenMigratingTheImportRange()
    {
        var store = OpenStore();
        var race = store.AddCompetition("Рогейн", new DateOnly(2027, 4, 17), isRogaine: true);
        store.AddCourse(race, "Попередня", "51");
        using (var connection = new SqliteConnection($"Data Source={Path.Combine(_directory.FullName, "test.db")}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                DROP TABLE rogaine_control_scores;
                CREATE TABLE rogaine_control_scores (
                    competition_id INTEGER NOT NULL REFERENCES rogaine_rules(competition_id) ON DELETE CASCADE,
                    station_code INTEGER NOT NULL CHECK(station_code > 0),
                    points INTEGER NOT NULL CHECK(points BETWEEN 0 AND 100000),
                    PRIMARY KEY (competition_id, station_code)
                );
                INSERT INTO rogaine_control_scores VALUES ($event, 51, 0);
                """;
            command.Parameters.AddWithValue("$event", race);
            command.ExecuteNonQuery();
        }

        store = OpenStore();
        store.ImportCourses(race, [new CourseImportChange("Імпорт", [new("51", 51), new("2147483647", int.MaxValue)])]);
        var scores = OpenStore().GetRogainePoints(race);
        Assert.Equal(0, scores[51]);
        Assert.Equal(214748364, scores[int.MaxValue]);
    }

    [Theory]
    [InlineData("<CourseData", "Не вдалося прочитати XML")]
    [InlineData("<ResultList xmlns='http://www.orienteering.org/datastandard/3.0' iofVersion='3.0'/>", "CourseData")]
    [InlineData("<CourseData xmlns='http://www.orienteering.org/datastandard/3.0' iofVersion='2.0.3'/>", "3.0")]
    [InlineData("<CourseData xmlns='http://www.orienteering.org/datastandard/3.0' iofVersion='3.0'><RaceCourseData/></CourseData>",
        "немає дистанцій")]
    [InlineData("<!DOCTYPE CourseData [<!ENTITY code '31'>]><CourseData/>", "Не вдалося прочитати XML")]
    public async Task RejectsInvalidOrWrongMessages(string xml, string message)
    {
        var error = await Assert.ThrowsAsync<RegistrationException>(() => Read(xml));
        Assert.Contains(message, error.Message);
    }

    [AvaloniaFact]
    public async Task PreviewCanRenameAndReplaceWhileKeepingGroupLinksAndReadouts()
    {
        var store = OpenStore();
        var race = AddRace(store);
        var original = AddGroupWithCourse(store, race.Id);
        var readoutId = AddReadout(store, race.Id);
        var oldResult = Assert.Single(Assert.Single(store.GetResults(race.Id)!.Groups).Rows);
        Assert.Equal(ReadoutStatus.Ok, oldResult.Status);

        store.AddCourse(race.Id, "Коротка", "56");
        var candidates = await Read(Wrap("""
            <Course><Name>Середня</Name><CourseControl><Control>31</Control></CourseControl>
              <CourseControl><Control>56</Control></CourseControl></Course>
            <Course><Name>Коротка</Name><CourseControl><Control>56</Control></CourseControl></Course>
            <Course><Name>Коротка</Name><CourseControl><Control>58</Control></CourseControl></Course>
            <Course><Name>Спринт</Name><CourseControl><Control>31</Control></CourseControl></Course>
            """));
        var notifications = new List<long>();
        store.ResultsChanged += notifications.Add;
        var window = new MainWindow(store);
        var dialog = new CourseImportDialog(store, race, "courses.xml", candidates);
        window.Show();
        try
        {
            var pending = dialog.ShowDialog<CourseImportResult?>(window);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var rows = Assert.IsAssignableFrom<IEnumerable<CourseImportRow>>(dialog.FindControl<ItemsControl>("Preview")!.ItemsSource).ToArray();
            Assert.Null(rows[0].Choice);
            Assert.False(rows[1].CanChoose);
            Assert.Equal(CourseImportAction.Add, rows[3].Choice?.Action);

            var replacementCheckBox = Assert.Single(dialog.GetVisualDescendants().OfType<CheckBox>(),
                checkBox => checkBox.DataContext == rows[0]);
            var renameCheckBox = Assert.Single(dialog.GetVisualDescendants().OfType<CheckBox>(),
                checkBox => checkBox.DataContext == rows[2]);
            var selectors = dialog.GetVisualDescendants().OfType<ComboBox>()
                .Where(combo => combo.IsVisible && combo.DataContext is CourseImportRow).ToArray();
            var replacement = Assert.Single(selectors, selector => selector.DataContext == rows[0]);
            Assert.False(replacement.IsEffectivelyEnabled);
            var selectPoint = replacementCheckBox.TranslatePoint(new Rect(replacementCheckBox.Bounds.Size).Center, dialog)!.Value;
            dialog.MouseDown(selectPoint, MouseButton.Left);
            dialog.MouseUp(selectPoint, MouseButton.Left);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.True(replacementCheckBox.IsChecked);
            Assert.True(replacement.IsEffectivelyEnabled);
            Assert.False(dialog.FindControl<Button>("ImportButton")!.IsEnabled);
            replacement.SelectedItem = rows[0].Options.Single(option => option.Action == CourseImportAction.Replace);
            renameCheckBox.IsChecked = true;
            var rename = Assert.Single(selectors, selector => selector.DataContext == rows[2]);
            rename.SelectedItem = rows[2].Options.Single(option => option.Action == CourseImportAction.Rename);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.True(rows[0].WarnAboutReadouts);
            var newName = Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>(),
                textBox => textBox.IsVisible && textBox.DataContext == rows[2]);
            newName.Text = "Мала";

            dialog.FindControl<Button>("ImportButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(new CourseImportResult(2, 1), await pending);
            var saved = store.GetCourses(race.Id);
            Assert.Contains(new Course(original.Id, original.Name, "31 56"), saved);
            Assert.Contains(saved, course => course.Name == "Мала" && course.Controls == "58");
            Assert.Equal(4, saved.Count);
            Assert.Equal(original.Id, Assert.Single(store.GetClasses(race.Id)).CourseId);
            Assert.Equal(readoutId, Assert.Single(store.GetReadouts(race.Id)).Id);
            Assert.Equal(ReadoutStatus.CourseError, Assert.Single(Assert.Single(store.GetResults(race.Id)!.Groups).Rows).Status);
            Assert.Equal([race.Id], notifications);
        }
        finally
        {
            if (dialog.IsVisible)
                dialog.Close();
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OffersNamesakeGroupsOnlyForFilesWithoutClassAssignments(bool hasClassAssignments)
    {
        var store = OpenStore();
        var race = AddRace(store);
        store.AddCourse(race.Id, "Коротка", "31");
        store.AddCourse(race.Id, "Естафетна", "39");
        var courseXml = """
            <Course><Name>Коротка</Name><CourseControl><Control>31</Control></CourseControl></Course>
            <Course><Name>Довга</Name><CourseControl><Control>42</Control></CourseControl></Course>
            <Course><Name>Естафетна</Name><CourseControl><Control>39</Control></CourseControl></Course>
            <Course><Name>Спринт</Name><CourseControl><Control>44</Control></CourseControl></Course>
            <Course><Name>Несумісна</Name><CourseControl><Control>43</Control><Score>2</Score></CourseControl></Course>
            """;
        if (hasClassAssignments)
            courseXml += "<ClassCourseAssignment><ClassName>Ж21</ClassName><CourseName>Довга</CourseName></ClassCourseAssignment>";
        var file = await Read(Wrap(courseXml));
        var window = new MainWindow(store);
        var dialog = new CourseImportDialog(store, race, "courses.xml", file);
        window.Show();
        try
        {
            var pending = dialog.ShowDialog<CourseImportResult?>(window);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var toggle = dialog.FindControl<CheckBox>("CreateGroups")!;
            Assert.NotEqual(true, toggle.IsChecked);
            Assert.Equal(!hasClassAssignments, toggle.IsEffectivelyVisible);
            var checkBoxes = dialog.GetVisualDescendants().OfType<CheckBox>().Where(checkBox => checkBox.DataContext is CourseImportRow)
                .ToDictionary(checkBox => ((CourseImportRow)checkBox.DataContext!).Course.Name);
            Assert.True(checkBoxes["Спринт"].IsChecked);
            Assert.False(checkBoxes["Естафетна"].IsEffectivelyVisible);
            Assert.False(checkBoxes["Несумісна"].IsEffectivelyVisible);
            checkBoxes["Спринт"].IsChecked = false;
            checkBoxes["Довга"].IsChecked = false;
            var import = dialog.FindControl<Button>("ImportButton")!;
            Assert.False(import.IsEnabled);
            checkBoxes["Довга"].IsChecked = true;
            if (toggle.IsEffectivelyVisible)
            {
                toggle.IsChecked = true;
                Assert.True(checkBoxes["Естафетна"].IsEffectivelyVisible);
                Assert.True(checkBoxes["Естафетна"].IsChecked);
                checkBoxes["Естафетна"].IsChecked = false;
            }

            import.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(new CourseImportResult(1, 0, hasClassAssignments ? 0 : 2), await pending);
            Assert.DoesNotContain(store.GetCourses(race.Id), course => course.Name == "Спринт");
            var groups = store.GetClasses(race.Id);
            Assert.Equal(hasClassAssignments ? 0 : 2, groups.Count);
            Assert.All(groups, group => Assert.Equal(group.Name, group.CourseName));
            Assert.DoesNotContain(groups, group => group.Name == "Спринт" || group.Name == "Естафетна");

            var importedFile = file with { Courses = file.Courses.Where(course => course.Name is "Коротка" or "Довга").ToArray() };
            var repeat = new CourseImportDialog(store, race, "courses.xml", importedFile);
            var repeated = repeat.ShowDialog<CourseImportResult?>(window);
            repeat.FindControl<CheckBox>("CreateGroups")!.IsChecked = true;
            Assert.False(repeat.FindControl<Button>("ImportButton")!.IsEnabled);
            repeat.Close();
            Assert.Null(await repeated);
        }
        finally
        {
            if (dialog.IsVisible)
                dialog.Close();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task MapsSelectedCourseControlsToStationCodesAndKeepsNamesInResultsAndReceipts()
    {
        var store = OpenStore();
        var race = AddRace(store);
        var file = await Read(Wrap("""
            <Course><Name>optimal</Name><CourseControl><Control>31</Control></CourseControl>
              <CourseControl><Control>92Т</Control></CourseControl><CourseControl><Control>92Т</Control></CourseControl></Course>
            <Course><Name>Інша</Name><CourseControl><Control>A31</Control></CourseControl></Course>
            """));
        var window = new MainWindow(store);
        var dialog = new CourseImportDialog(store, race, "courses.xml", file);
        window.Show();
        try
        {
            var pending = dialog.ShowDialog<CourseImportResult?>(window);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var mappings = dialog.FindControl<ItemsControl>("CodeMappings")!;
            var import = dialog.FindControl<Button>("ImportButton")!;
            Assert.Equal(["92Т", "A31"], Mappings().Select(mapping => mapping.Name));
            Assert.Equal(92, Mappings()[0].Code);
            Assert.Null(Mappings()[1].Code);
            Assert.False(import.IsEnabled);
            Assert.Single(dialog.GetVisualDescendants().OfType<CheckBox>(), box => box.DataContext is CourseImportRow
                { Course.Name: "Інша" }).IsChecked = false;
            Assert.Equal("92Т", Assert.Single(Mappings()).Name);
            Assert.True(import.IsEnabled);

            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var codeBox = Assert.Single(mappings.GetVisualDescendants().OfType<TextBox>());
            Assert.Equal("92", codeBox.Text);
            codeBox.Text = "0";
            Assert.False(import.IsEnabled);
            codeBox.Text = "31";
            var duplicates = dialog.FindControl<TextBlock>("DuplicateCodes")!;
            Assert.True(duplicates.IsVisible);
            Assert.Contains("31 — 31, 92Т", duplicates.Text);
            codeBox.Text = "96";
            Assert.False(duplicates.IsVisible);
            Assert.True(import.IsEnabled);
            import.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(new CourseImportResult(1, 0), await pending);

            var reopened = OpenStore();
            var course = Assert.Single(reopened.GetCourses(race.Id));
            Assert.Equal("31 96 96", course.Controls);
            Assert.Equal([31, 96, 96], course.GetControlCodes());
            reopened.AddClass(race.Id, "Аматори", course.Id);
            reopened.AddParticipants(race.Id, [new ParticipantRow { FamilyName = "Коваль", GivenName = "Ірина", ClassName = "Аматори", Chip = "101" }]);
            var start = new DateTimeOffset(2027, 4, 17, 12, 0, 0, TimeSpan.FromHours(3));
            var finish = start.AddMinutes(10);
            CardPunch[] full = [new(31, start.AddMinutes(1)), new(96, start.AddMinutes(2)), new(96, start.AddMinutes(3))];
            var completeId = reopened.AddReadout(race.Id, new CardReadoutInput(101, finish, start, finish, full));
            Assert.Equal(ReadoutStatus.Ok, Assert.Single(Assert.Single(reopened.GetResults(race.Id)!.Groups).Rows).Status);
            var complete = Assert.Single(reopened.GetReadouts(race.Id), row => row.Id == completeId);
            Assert.Equal(["31", "92Т", "92Т", "Фініш"], SplitReceipt.From(race, complete, course, full).Rows.Select(row => row.Control));

            var partial = full[..2];
            var partialId = reopened.AddReadout(race.Id, new CardReadoutInput(101, finish.AddMinutes(1), start, finish, partial));
            Assert.Equal(ReadoutStatus.CourseError, Assert.Single(Assert.Single(reopened.GetResults(race.Id)!.Groups).Rows).Status);
            var missing = Assert.Single(CourseCheck.Compare(course, partial), comparison => comparison.Match == PunchMatch.Missing);
            Assert.Equal("92Т", new PunchComparisonRow(missing).Expected);
            var incomplete = Assert.Single(reopened.GetReadouts(race.Id), row => row.Id == partialId);
            Assert.Contains(SplitReceipt.From(race, incomplete, course, partial).Rows, row => row.ControlLabel == "92Т\u00a0×");

            var edit = new CourseDialog(reopened, race.Id, course, copy: false);
            var editing = edit.ShowDialog<bool>(window);
            Assert.Equal("31 96 96", edit.FindControl<TextBox>("ControlsInput")!.Text);
            edit.FindControl<TextBox>("ControlsInput")!.Text = "31 96 93";
            edit.FindControl<Button>("SaveButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(await editing);
            var updated = Assert.Single(reopened.GetCourses(race.Id));
            Assert.Equal(["31", "92Т", "93"], updated.GetControls().Select(control => control.Name));
            Assert.Equal([31, 96, 93], updated.GetControlCodes());

            ControlCodeMapping[] Mappings() => Assert.IsAssignableFrom<IEnumerable<ControlCodeMapping>>(mappings.ItemsSource).ToArray();
        }
        finally
        {
            if (dialog.IsVisible)
                dialog.Close();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task CoordinatesImportIntoTheSharedDirectoryAndCourseEditorsUseOnlyCodes()
    {
        var store = OpenStore();
        var race = AddRace(store);
        var file = await Read(Wrap("""
            <Control type="Start"><Id>STA1</Id><Position lat="50.2" lng="28.6"/></Control>
            <Control><Id>92Т</Id><Position lat="50.234654697690239" lng="28.60102461439341"/>
              <MapPosition x="36.72" y="-6.15"/></Control>
            <Control><Id>101</Id><MapPosition x="15" y="890" unit="px"/></Control>
            <Control><Id>999</Id><Position lat="50.2" lng="28.7"/></Control>
            <Course><Name>optimal</Name><CourseControl><Control>STA1</Control></CourseControl>
              <CourseControl><Control>92Т</Control></CourseControl><CourseControl><Control>101</Control></CourseControl></Course>
            <Course><Name>Коротка</Name><CourseControl><Control>92Т</Control></CourseControl></Course>
            """));
        var window = new MainWindow(store);
        var dialog = new CourseImportDialog(store, race, "courses.xml", file);
        window.Show();
        try
        {
            var pending = dialog.ShowDialog<CourseImportResult?>(window);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.False(dialog.FindControl<TextBlock>("DuplicateCodes")!.IsVisible);
            var import = dialog.FindControl<Button>("ImportButton")!;
            Assert.True(import.IsEnabled);
            import.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(new CourseImportResult(2, 0), await pending);

            var reopened = OpenStore();
            var points = reopened.GetControlPoints(race.Id);
            Assert.Equal(3, points.Count);
            var shared = Assert.Single(points, point => point.Name == "92Т");
            Assert.Equal(92, shared.Code);
            Assert.Equal(new GeoPosition(50.234654697690239, 28.60102461439341), shared.Position);
            Assert.Equal(new MapPosition(36.72, -6.15), shared.MapPosition);
            Assert.Equal(new MapPosition(15, 890, "px"), Assert.Single(points, point => point.Code == 101).MapPosition);
            Assert.Null(Assert.Single(points, point => point.Name == "STA1").Code);
            var original = Assert.Single(reopened.GetCourses(race.Id), course => course.Name == "optimal");
            Assert.Equal("92 101", original.Controls);
            window.FindControl<Button>("ControlPointsNav")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(window.FindControl<Grid>("ControlPointsPage")!.IsVisible);
            Assert.Equal(3, Assert.IsAssignableFrom<IEnumerable<ControlPoint>>(
                window.FindControl<DataGrid>("ControlPointsGrid")!.ItemsSource).Count());

            var pointEditor = new ControlPointDialog(reopened, race.Id, shared);
            var edited = pointEditor.ShowDialog<bool>(window);
            pointEditor.FindControl<TextBox>("NameInput")!.Text = "Спільна точка";
            pointEditor.FindControl<TextBox>("CodeInput")!.Text = "93";
            pointEditor.FindControl<TextBox>("XInput")!.Text = "37,5";
            Assert.Single(pointEditor.GetVisualDescendants().OfType<Button>(), button => button.IsDefault)
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(await edited);
            Assert.Equal(new MapPosition(37.5, -6.15), Assert.Single(reopened.GetControlPoints(race.Id), point => point.Id == shared.Id).MapPosition);
            Assert.All(reopened.GetCourses(race.Id), course =>
            {
                Assert.Equal(93, course.GetControlCodes()[0]);
                Assert.Equal("Спільна точка", course.GetControls()[0].Name);
            });
        }
        finally
        {
            if (dialog.IsVisible)
                dialog.Close();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ReimportCanUpdateLengthWithTheSameControls()
    {
        var store = OpenStore();
        var race = AddRace(store);
        store.AddCourse(race.Id, "Середня", "31 42");
        var course = Assert.Single((await Read(Wrap("""
            <Course><Name>Середня</Name><Length>4400</Length>
              <CourseControl><Control>31</Control></CourseControl>
              <CourseControl><Control>42</Control></CourseControl></Course>
            """))).Courses);
        var target = Assert.Single(store.GetCourseImportTargets(race.Id));
        var row = new CourseImportRow(course, target, repeatedName: false, hasNamesakeGroup: false, "Середня (імпорт)");
        Assert.Equal("Середня · 4,4 км", row.DisplayName);
        row.IsSelected = true;
        row.Choice = Assert.Single(row.Options, option => option.Action == CourseImportAction.Replace);
        Assert.Equal(new CourseImportResult(0, 1), store.ImportCourses(race.Id, [row.GetChange(CourseControl.ParseCode)!]));

        var reopened = OpenStore();
        var saved = Assert.Single(reopened.GetCourses(race.Id));
        Assert.Equal(target.Course.Id, saved.Id);
        Assert.Equal(4400, saved.LengthMeters);
        Assert.Equal("Середня · 4,4 км", saved.DisplayName);
        reopened.AddClass(race.Id, "Ж21", saved.Id);
        reopened.AddParticipants(race.Id, [new ParticipantRow { FamilyName = "Коваль", GivenName = "Ірина", ClassName = "Ж21" }]);
        var protocol = reopened.GetStartProtocol(race.Id);
        Assert.Equal(4400, Assert.Single(protocol.Entries).CourseLengthMeters);

        var window = new MainWindow(reopened);
        window.Show();
        try
        {
            window.FindControl<Button>("CoursesNav")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var grid = window.FindControl<DataGrid>("CoursesGrid")!;
            var labels = grid.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible).Select(text => text.Text);
            Assert.Contains(saved.Name, labels);
            Assert.Contains("4,4 км", labels);
            grid.SelectedIndex = 0;
            Assert.Equal("31 42", window.FindControl<SelectableTextBlock>("SelectedCourseControls")!.Text);
        }
        finally
        {
            window.Close();
        }

        reopened.UpdateCourse(race.Id, saved.Id, "Середня нова назва", "31 42");
        reopened.CopyCourse(race.Id, saved.Id, "Копія", "31 42");
        Assert.All(reopened.GetCourses(race.Id), item => Assert.Equal(4400, item.LengthMeters));
        reopened.UpdateCourse(race.Id, saved.Id, "Середня нова назва", "31 56");
        Assert.Null(Assert.Single(reopened.GetCourses(race.Id), item => item.Id == saved.Id).LengthMeters);
    }

    [Fact]
    public void OlderCourseSequenceViewIsUpdatedDuringMigration()
    {
        var store = OpenStore();
        var race = AddRace(store);
        store.AddCourse(race.Id, "Середня", "31 42");
        var path = Path.Combine(_directory.FullName, "test.db");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                DROP VIEW course_sequences;
                ALTER TABLE courses DROP COLUMN length_meters;
                CREATE VIEW course_sequences AS
                    SELECT id, name, competition_id, '31 42' AS controls, NULL AS control_names FROM courses;
                """;
            command.ExecuteNonQuery();
        }

        var reopened = OpenStore();
        var course = Assert.Single(reopened.GetCourses(race.Id));
        Assert.Equal("31 42", course.Controls);
        Assert.Equal("Середня", course.DisplayName);
        Assert.Null(course.LengthMeters);
    }

    [Fact]
    public void CreatingNamesakeGroupsUsesFinalNamesAndPreservesExistingAssignments()
    {
        var store = OpenStore();
        var race = AddRace(store);
        store.AddCourse(race.Id, "Коротка", "31");
        store.AddCourse(race.Id, "Середня", "42");
        var courses = store.GetCourses(race.Id);
        var shortCourse = Assert.Single(courses, course => course.Name == "Коротка");
        var target = Assert.Single(store.GetCourseImportTargets(race.Id), course => course.Course.Name == "Середня");
        store.AddClass(race.Id, "середня", shortCourse.Id);

        var result = store.ImportCourses(race.Id, [new("Довга (копія)", [new("60", 60)]), new("Середня", [new("42", 42), new("56", 56)], target)],
            createGroups: true, matchingCourses: [shortCourse]);
        Assert.Equal(new CourseImportResult(1, 1, 2, 1), result);
        var groups = store.GetClasses(race.Id);
        Assert.Equal(shortCourse.Id, Assert.Single(groups, group => group.Name == "середня").CourseId);
        Assert.Equal(shortCourse.Id, Assert.Single(groups, group => group.Name == "Коротка").CourseId);
        Assert.Equal("Довга (копія)", Assert.Single(groups, group => group.Name == "Довга (копія)").CourseName);
        Assert.Equal("42 56", Assert.Single(store.GetCourses(race.Id), course => course.Id == target.Course.Id).Controls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExistingCoursesUseSharedPointsAfterMigration(bool hasNames)
    {
        var path = Path.Combine(_directory.FullName, "legacy.db");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE competitions (id INTEGER PRIMARY KEY, name TEXT NOT NULL, race_date TEXT NOT NULL);
                CREATE TABLE courses (id INTEGER PRIMARY KEY, competition_id INTEGER NOT NULL REFERENCES competitions(id),
                    name TEXT NOT NULL, controls TEXT NOT NULL, UNIQUE(competition_id, id), UNIQUE(competition_id, name));
                INSERT INTO competitions VALUES (1, 'Тест', '2026-12-17');
                INSERT INTO courses VALUES (1, 1, 'Середня', '31 92');
                """;
            command.ExecuteNonQuery();
            if (hasNames)
            {
                command.CommandText = """
                    ALTER TABLE courses ADD COLUMN control_names TEXT;
                    UPDATE courses SET control_names = '["31","92Т"]';
                    """;
                command.ExecuteNonQuery();
            }
        }

        var store = new EventStore(path);
        Assert.Equal("31 92", Assert.Single(store.GetCourses(1)).Controls);
        var alias = Assert.Single(store.GetControlPoints(1), point => point.Code == 92);
        Assert.Equal(hasNames ? "92Т" : "92", alias.Name);
        store.UpdateControlPoint(1, alias with { Name = "Новий КП", Code = 93 });
        var reopened = new EventStore(path);
        var course = Assert.Single(reopened.GetCourses(1));
        Assert.Equal(["31", "Новий КП"], course.GetControls().Select(control => control.Name));
        Assert.Equal([31, 93], course.GetControlCodes());
    }

    [Fact]
    public void LateConflictsAndNewReadoutsRollBackTheWholeImport()
    {
        var store = OpenStore();
        var race = AddRace(store);
        var original = AddGroupWithCourse(store, race.Id);
        var target = Assert.Single(store.GetCourseImportTargets(race.Id));
        var notifications = new List<long>();
        store.ResultsChanged += notifications.Add;

        Assert.Throws<RegistrationException>(() => store.ImportCourses(race.Id,
            [new("Нова", [new("60", 60)]), new("Нова", [new("62", 62)])], createGroups: true));
        Assert.Equal(original, Assert.Single(store.GetCourses(race.Id)));
        Assert.Single(store.GetClasses(race.Id));
        Assert.Empty(notifications);

        AddReadout(store, race.Id);
        notifications.Clear();
        var error = Assert.Throws<RegistrationException>(() => store.ImportCourses(race.Id,
            [new("Нова", [new("60", 60)]), new(original.Name, [new("31", 31), new("56", 56)], target)]));
        Assert.Contains("з’явилися зчитки", error.Message);
        Assert.Equal(original, Assert.Single(store.GetCourses(race.Id)));
        Assert.Empty(notifications);

        target = Assert.Single(store.GetCourseImportTargets(race.Id));
        store.UpdateCourse(race.Id, original.Id, original.Name, "31 42 56");
        notifications.Clear();
        error = Assert.Throws<RegistrationException>(() => store.ImportCourses(race.Id,
            [new("Нова", [new("60", 60)]), new(original.Name, [new("31", 31), new("56", 56)], target)]));
        Assert.Contains("змінилася", error.Message);
        Assert.Equal("31 42 56", Assert.Single(store.GetCourses(race.Id)).Controls);
        Assert.Empty(notifications);
    }

    private EventStore OpenStore() => new(Path.Combine(_directory.FullName, "test.db"));

    private static Competition AddRace(EventStore store)
    {
        store.AddCompetition("Весняний старт", new DateOnly(2027, 4, 17));
        return Assert.Single(store.GetCompetitions());
    }

    private static Course AddGroupWithCourse(EventStore store, long raceId)
    {
        store.AddCourse(raceId, "Середня", "31 42");
        var course = Assert.Single(store.GetCourses(raceId));
        store.AddClass(raceId, "Ж21", course.Id);
        store.AddParticipants(raceId,
            [new ParticipantRow { FamilyName = "Коваль", GivenName = "Ірина", ClassName = "Ж21", Chip = "101" }]);
        return course;
    }

    private static long AddReadout(EventStore store, long raceId)
    {
        var start = new DateTimeOffset(2027, 4, 17, 12, 0, 0, TimeSpan.FromHours(3));
        return store.AddReadout(raceId, new CardReadoutInput(101, start.AddMinutes(25), start, start.AddMinutes(24),
            [new(31, null), new(42, null)]));
    }

    private static string Wrap(string courses) => $"""
        <CourseData xmlns="http://www.orienteering.org/datastandard/3.0" iofVersion="3.0">
          <Event><Name>Кубок</Name></Event>
          <RaceCourseData>{courses}</RaceCourseData>
        </CourseData>
        """;

    private static async Task<IofCourseFile> Read(string xml, bool isRogaine = false)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        return await IofCourseImport.ReadAsync(input, isRogaine);
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
