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
        Assert.Equal([("Довга", "31 99 31", "2"), ("Довга", "81", "3")],
            file.Courses.Select(course => (course.Name, course.Controls, course.Race)));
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
        Assert.Equal("31", courses[0].Controls);
        Assert.Contains(message, courses[1].Issue);
        Assert.Empty(courses[1].Controls);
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
            Assert.False(import.IsEnabled);
            Assert.Equal(["92Т", "A31"], Mappings().Select(mapping => mapping.Name));

            dialog.FindControl<Button>("UseSuggestions")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(92, Mappings()[0].Code);
            Assert.Null(Mappings()[1].Code);
            Assert.False(import.IsEnabled);
            Assert.Single(dialog.GetVisualDescendants().OfType<CheckBox>(), box => box.DataContext is CourseImportRow
                { Course.Name: "Інша" }).IsChecked = false;
            Assert.Equal("92Т", Assert.Single(Mappings()).Name);
            Assert.True(import.IsEnabled);

            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var codeBox = Assert.Single(mappings.GetVisualDescendants().OfType<TextBox>());
            codeBox.Text = "0";
            Assert.False(import.IsEnabled);
            codeBox.Text = "92";
            Assert.True(import.IsEnabled);
            import.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(new CourseImportResult(1, 0), await pending);

            var reopened = OpenStore();
            var course = Assert.Single(reopened.GetCourses(race.Id));
            Assert.Equal("31 92Т 92Т", course.DisplayControls);
            Assert.Equal([31, 92, 92], course.GetControlCodes());
            reopened.AddClass(race.Id, "Аматори", course.Id);
            reopened.AddParticipants(race.Id, [new ParticipantRow { FamilyName = "Коваль", GivenName = "Ірина", ClassName = "Аматори", Chip = "101" }]);
            var start = new DateTimeOffset(2027, 4, 17, 12, 0, 0, TimeSpan.FromHours(3));
            var finish = start.AddMinutes(10);
            CardPunch[] full = [new(31, start.AddMinutes(1)), new(92, start.AddMinutes(2)), new(92, start.AddMinutes(3))];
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
            Assert.Contains(SplitReceipt.From(race, incomplete, course, partial).Rows, row => row.Control == "92Т" && row.Issue == "Пропущено");

            var edit = new CourseDialog(reopened, race.Id, course, copy: false);
            var editing = edit.ShowDialog<bool>(window);
            var editRows = Assert.IsAssignableFrom<IEnumerable<CourseControlInput>>(edit.FindControl<ItemsControl>("NamedControls")!.ItemsSource).ToArray();
            editRows[2].Name = "Третій КП";
            editRows[2].Code = "93";
            edit.FindControl<Button>("SaveButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(await editing);
            var updated = Assert.Single(reopened.GetCourses(race.Id));
            Assert.Equal("31 92Т Третій КП", updated.DisplayControls);
            Assert.Equal([31, 92, 93], updated.GetControlCodes());

            ControlCodeMapping[] Mappings() => Assert.IsAssignableFrom<IEnumerable<ControlCodeMapping>>(mappings.ItemsSource).ToArray();
        }
        finally
        {
            if (dialog.IsVisible)
                dialog.Close();
            window.Close();
        }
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

    [Fact]
    public void ExistingCoursesUseNumericNamesAfterMigrationAndCanSaveAliases()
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
        }

        var store = new EventStore(path);
        Assert.Equal("31 92", Assert.Single(store.GetCourses(1)).DisplayControls);
        store.UpdateCourse(1, 1, "Середня", [new("31", 31), new("92Т", 92)]);
        var reopened = new EventStore(path);
        var course = Assert.Single(reopened.GetCourses(1));
        Assert.Equal("31 92Т", course.DisplayControls);
        Assert.Equal([31, 92], course.GetControlCodes());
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

    private static async Task<IofCourseFile> Read(string xml)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        return await IofCourseImport.ReadAsync(input);
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
