using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class MainWindow
{
    private Course? SelectedCourse => (CoursesGrid.SelectedItem as CourseListRow)?.Course;
    private RaceClass? SelectedRaceClass => (ClassesGrid.SelectedItem as ClassListRow)?.Group;

    private void InitializeDirectoryEditing()
    {
        BindEditor<ClassListRow>(ClassesGrid, row => OpenRaceClassDialog(row.Group));
        BindEditor<CourseListRow>(CoursesGrid, row => OpenCourseDialog(row.Course));
        BindEditor<Club>(ClubsGrid, EditClubAsync);
        BindEditor<RogaineTeam>(RogaineTeamsGrid, EditRogaineTeamAsync);
        BindEditor<RelayTeam>(RelayTeamsGrid, EditRelayTeamAsync);
        BindEditor<ControlPoint>(ControlPointsGrid, ShowControlPointDialog);

        static void BindEditor<TRow>(DataGrid grid, Func<TRow, Task> edit)
        {
            grid.DoubleTapped += async (_, e) =>
            {
                if (e.Source is Visual source && source.FindAncestorOfType<DataGridRow>(includeSelf: true)?.DataContext is TRow row)
                {
                    e.Handled = true;
                    await edit(row);
                }
            };
            grid.AddHandler(KeyDownEvent, async (_, e) =>
            {
                if (e.Key == Key.F2 && e.KeyModifiers == KeyModifiers.None && grid.SelectedItem is TRow row)
                {
                    e.Handled = true;
                    await edit(row);
                }
            }, RoutingStrategies.Tunnel);
        }
    }

    private void RefreshSetup(long eventId, long? selectedCourse = null, long? selectedClass = null) =>
        UpdateSetup(_store.GetCourses(eventId), _store.GetClasses(eventId), selectedCourse, selectedClass);

    private void UpdateSetup(IReadOnlyList<Course> courses, IReadOnlyList<RaceClass> classes,
        long? selectedCourse = null, long? selectedClass = null)
    {
        _courses = courses;
        _classes = classes;
        AddClassButton.IsEnabled = courses.Count > 0;
        ClassCourseHint.IsVisible = courses.Count == 0;
        AddParticipantButton.IsEnabled = PasteButton.IsEnabled = classes.Count > 0;
        ParticipantsHint.Text = classes.Count == 0
            ? "Спочатку додайте групу й дистанцію."
            : "Подвійне клацання відкриває клітинку для редагування. Enter зберігає зміну.";

        selectedCourse ??= SelectedCourse?.Id;
        var reservations = _event is { IsRelay: true } competition ? _store.GetRelayCourseReservations(competition.Id) : [];
        var relayCourses = from reservation in reservations
                           from courseId in reservation.CourseIds
                           select (CourseId: courseId, reservation.GroupId, reservation.Bib);
        var relayGroups = from raceClass in classes
                          join link in relayCourses on raceClass.Id equals link.GroupId
                          select (link.CourseId, raceClass.Name);
        var groupNames = classes.Select(group => (group.CourseId, group.Name)).Concat(relayGroups)
            .Distinct().ToLookup(link => link.CourseId, link => link.Name);
        var teamNumbers = relayCourses.ToLookup(link => link.CourseId, link => link.Bib);
        CoursesGrid.Columns.First(column => Equals(column.ColumnKey, "relay-team-numbers")).IsVisible = reservations.Count > 0;
        var rows = courses.Select(course => new CourseListRow(course,
            groupNames.Contains(course.Id) ? string.Join(", ", groupNames[course.Id]) : "—",
            teamNumbers[course.Id].Distinct().Order().ToArray())).ToArray();
        CoursesGrid.SelectedIndex = -1;
        CoursesGrid.ItemsSource = rows;
        CoursesEmpty.IsVisible = rows.Length == 0;
        if (rows.FirstOrDefault(row => row.Course.Id == selectedCourse) is { } selection)
            CoursesGrid.SelectedItem = selection;
        UpdateCourseSelection();
        RefreshClassList(selectedClass, reservations);
    }

    private void RefreshClassList(long? selectedClass = null, IReadOnlyList<RelayCourseReservation>? reservations = null)
    {
        selectedClass ??= SelectedRaceClass?.Id;
        var counts = _participants.ToLookup(row => row.ClassName, StringComparer.OrdinalIgnoreCase);
        reservations ??= _event is { IsRelay: true } relay ? _store.GetRelayCourseReservations(relay.Id) : [];
        var byGroup = reservations.ToLookup(reservation => reservation.GroupId);
        var hasForking = reservations.Count > 0;
        ClassesGrid.Columns.First(column => Equals(column.ColumnKey, "course")).IsVisible = !hasForking;
        ClassesGrid.Columns.First(column => Equals(column.ColumnKey, "relay-variants")).IsVisible = hasForking;
        ClassesGrid.Columns.First(column => Equals(column.ColumnKey, "relay-reserved-numbers")).IsVisible = hasForking;
        var applied = _event is { } competition ? _store.GetAppliedScoringRules(competition.Id) : null;
        var rule = applied?.Team;
        var method = applied is null ? _event?.TeamScoring ?? TeamScoring.None : TeamScoring.None;
        var assignments = rule is not null && _event is { } race ? _store.GetScoringCategories(race.Id, rule.Id) : null;
        ClassTeamMethod.Text = $"Командний залік · {rule?.Name ?? TeamResults.MethodLabel(method)}";
        ClassesGrid.Columns.First(column => Equals(column.ColumnKey, "team-category")).IsVisible = rule is not null || method != TeamScoring.None;
        var rows = _classes.Select(group => new ClassListRow(group, counts[group.Name].Count(), method, rule,
            assignments?.GetValueOrDefault(group.Id),
            byGroup[group.Id].SelectMany(reservation => reservation.CourseIds).Distinct().Count(),
            byGroup[group.Id].Select(reservation => reservation.Bib).Distinct().Order().ToArray())).ToArray();
        ClassesGrid.SelectedIndex = -1;
        ClassesGrid.ItemsSource = rows;
        ClassesEmpty.IsVisible = rows.Length == 0;
        if (rows.FirstOrDefault(row => row.Group.Id == selectedClass) is { } selection)
            ClassesGrid.SelectedItem = selection;
        UpdateClassActions();
    }

    private void SortCourses(object? sender, DataGridColumnEventArgs e)
    {
        if (Equals(e.Column.ColumnKey, "length"))
            SortNullableColumn(CoursesGrid, e, (CourseListRow row) => row.Course.LengthMeters);
        else if (Equals(e.Column.ColumnKey, "relay-team-numbers"))
            SortNullableColumn(CoursesGrid, e, (CourseListRow row) => row.FirstTeamNumber);
    }

    private void SortClasses(object? sender, DataGridColumnEventArgs e)
    {
        if (Equals(e.Column.ColumnKey, "relay-reserved-numbers"))
            SortNullableColumn(ClassesGrid, e, (ClassListRow row) => row.FirstReservedRelayNumber);
    }

    private void ClassSelectionChanged(object? sender, SelectionChangedEventArgs e) => UpdateClassActions();

    private void UpdateClassActions() =>
        EditClassButton.IsEnabled = CopyClassButton.IsEnabled = DeleteClassButton.IsEnabled = ClassesGrid.SelectedIndex >= 0;

    private void CourseSelectionChanged(object? sender, SelectionChangedEventArgs e) => UpdateCourseSelection();

    private void UpdateCourseSelection()
    {
        var course = CoursesGrid.SelectedIndex >= 0 ? SelectedCourse : null;
        EditCourseButton.IsEnabled = CopyCourseButton.IsEnabled = DeleteCourseButton.IsEnabled = course is not null;
        CourseControlsPanel.IsVisible = course is not null;
        SelectedCourseControls.Text = course?.Controls;
        var defaultLimit = _event?.Rogaine?.LimitMinutes;
        SelectedCourseLimit.IsVisible = course is not null && (course.TimeLimitMinutes.HasValue || defaultLimit.HasValue);
        SelectedCourseLimit.Text = course?.TimeLimitMinutes is int limit
            ? $"Ліміт часу · {CourseTimeLimit.FormatHours(limit)} год"
            : defaultLimit is int generalLimit ? $"Загальний ліміт часу · {CourseTimeLimit.FormatHours(generalLimit)} год" : null;
    }

    private async void CreateCourse(object? sender, RoutedEventArgs e) => await OpenCourseDialog(null);

    private async void EditCourse(object? sender, RoutedEventArgs e)
    {
        if (SelectedCourse is { } course)
            await OpenCourseDialog(course);
    }

    private async void CopyCourse(object? sender, RoutedEventArgs e)
    {
        if (SelectedCourse is { } course)
            await OpenCourseDialog(course, copy: true);
    }

    private Task OpenCourseDialog(Course? course, bool copy = false) => ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition)
            return;

        var dialog = new CourseDialog(_store, competition.Id, course, copy, competition.Rogaine?.LimitMinutes);
        if (await dialog.ShowDialog<bool>(this) && _event?.Id == competition.Id)
            RefreshSetup(competition.Id, selectedCourse: dialog.SavedCourseId);
    });

    private async void CreateRaceClass(object? sender, RoutedEventArgs e)
    {
        if (_courses.Count > 0)
            await OpenRaceClassDialog(null);
    }

    private async void EditRaceClass(object? sender, RoutedEventArgs e)
    {
        if (SelectedRaceClass is { } group)
            await OpenRaceClassDialog(group);
    }

    private async void CopyRaceClass(object? sender, RoutedEventArgs e)
    {
        if (SelectedRaceClass is { } group)
            await OpenRaceClassDialog(group, copy: true);
    }

    private Task OpenRaceClassDialog(RaceClass? group, bool copy = false) => ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition)
            return;

        var dialog = new RaceClassDialog(_store, competition.Id, group, copy, competition.TeamScoring, SelectedCourse?.Id);
        if (await dialog.ShowDialog<bool>(this) && _event?.Id == competition.Id)
        {
            RefreshSetup(competition.Id, selectedClass: dialog.SavedClassId);
            RefreshParticipants(competition.Id);
        }
    });
}

internal sealed record CourseListRow(Course Course, string Groups, int[] TeamNumbers)
{
    public string LengthText => Course.LengthMeters is double meters ? Course.FormatLength(meters) : "—";
    public int ControlCount { get; } = Course.GetControlCodes().Length;
    public string TeamNumbersText { get; } = TeamNumbers.Length == 0 ? "—" : string.Join(", ", TeamNumbers);
    public int? FirstTeamNumber => TeamNumbers.Length == 0 ? null : TeamNumbers[0];
}

internal sealed record ClassListRow(RaceClass Group, int ParticipantCount, TeamScoring Method,
    ScoringRule? Rule, string? CategoryId, int RelayVariantCount, int[] ReservedRelayNumbers)
{
    public string ReservedRelayNumbersText { get; } = FormatNumberRanges(ReservedRelayNumbers);
    public int? FirstReservedRelayNumber => ReservedRelayNumbers.Length == 0 ? null : ReservedRelayNumbers[0];

    private static string FormatNumberRanges(int[] numbers)
    {
        if (numbers.Length == 0)
            return "—";

        var ranges = new List<string>();
        var start = numbers[0];
        var end = start;
        foreach (var number in numbers.AsSpan(1))
        {
            if (number - end != 1)
            {
                ranges.Add(FormatRange(start, end));
                start = number;
            }
            end = number;
        }
        ranges.Add(FormatRange(start, end));
        return string.Join(", ", ranges);

        static string FormatRange(int start, int end) => start == end ? $"{start}" : $"{start}–{end}";
    }

    public string TeamCategoryLabel
    {
        get
        {
            if (Rule is { } rule)
            {
                var assigned = CategoryId ?? BuiltInScoringRules.LegacyCategory(rule, Group.TeamCategory);
                var resolved = rule.Team!.Resolve(Group.Name, assigned);
                if (assigned == ScoringCategory.Excluded)
                    return "Поза командним заліком · Вручну";
                if (resolved is null)
                    return "Без категорії";
                return $"{resolved.Name} · {(assigned is null or ScoringCategory.Automatic ? "Автоматично" : "Вручну")}";
            }
            var category = Group.TeamCategory;
            var manual = category == TeamCategory.Excluded || category != TeamCategory.Automatic &&
                (Method == TeamScoring.None || TeamResults.CategoryMethod(category) == Method);
            if (manual)
                return $"{TeamResults.CategoryLabel(category)} · Вручну";

            return Method == TeamScoring.None ? "Автоматично" : $"{EffectiveLabel(Method)} · Автоматично";
        }
    }

    public string TeamCategoryDetails
    {
        get
        {
            var category = Group.TeamCategory;
            var label = TeamCategoryLabel;
            if (Rule is not null)
            {
                var legacyMethod = TeamResults.CategoryMethod(category);
                return CategoryId is null && legacyMethod != TeamScoring.None && BuiltInScoringRules.LegacyCategory(Rule, category) is null
                    ? $"{label} · Вручну для «{TeamResults.MethodLabel(legacyMethod)}» — {TeamResults.CategoryLabel(category)}"
                    : label;
            }
            if (category == TeamCategory.Excluded)
                return label;

            var savedMethod = TeamResults.CategoryMethod(category);
            if (Method == TeamScoring.None)
                return category == TeamCategory.Automatic
                    ? $"{label} · Пліч-о-пліч — {EffectiveLabel(TeamScoring.SideBySide)} · Військовий — {EffectiveLabel(TeamScoring.Military)}"
                    : $"{TeamResults.MethodLabel(savedMethod)} · {label}";

            return category == TeamCategory.Automatic || savedMethod == Method ? label
                : $"{label} · Вручну для «{TeamResults.MethodLabel(savedMethod)}» — {TeamResults.CategoryLabel(category)}";
        }
    }

    private string EffectiveLabel(TeamScoring method) =>
        TeamResults.CategoryLabel(TeamResults.ResolveCategory(method, Group.Name, Group.TeamCategory));
}
