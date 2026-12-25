using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class CourseImportDialog : Window
{
    private readonly EventStore _store;
    private readonly long _eventId;
    private readonly List<CourseImportRow> _rows = [];
    private readonly IReadOnlyList<ControlPoint> _existingPoints;
    private readonly IofCourseFile _file;
    private readonly RelayCourseImportState? _relayState;
    private readonly Dictionary<IofCourse, CourseImportRow> _bySource = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, (ComboBox Picker, RelayCourseImportGroup[] Options)> _relayGroups = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ControlCodeMapping> _mappings = new(StringComparer.Ordinal);
    private ControlCodeMapping[] _activeMappings = [];
    private RelayCourseImportTeam[] _relayPlan = [];
    private bool _relayHasErrors;

    internal CourseImportDialog(EventStore store, Competition competition, string fileName, IofCourseFile file)
    {
        _store = store;
        _eventId = competition.Id;
        _file = file;
        _existingPoints = store.GetControlPoints(competition.Id);
        if (competition.IsRelay && (file.RelayAssignments.Count > 0 || file.RelayAssignmentErrors.Count > 0))
            _relayState = store.GetRelayCourseImportState(competition.Id);
        InitializeComponent();
        ImportSource.Text = $"{fileName} → {competition.DisplayName}";
        GroupOption.IsVisible = !file.HasClassAssignments && _relayState is null;
        ImportRelayAssignments.IsVisible = _relayState is not null;

        var targets = store.GetCourseImportTargets(competition.Id)
            .ToDictionary(item => item.Course.Name, StringComparer.OrdinalIgnoreCase);
        var existingGroups = store.GetClasses(competition.Id).Select(group => group.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var scoredCodes = _existingPoints.Where(point => point.AssignedPoints.HasValue && point.Code.HasValue)
            .Select(point => point.Code!.Value).ToHashSet();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reserved = targets.Keys.Concat(file.Courses.Select(course => course.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var course in file.Courses)
        {
            targets.TryGetValue(course.Name, out var target);
            var repeated = course.Issue is null && !seen.Add(course.Name);
            var addsPoints = target is not null && competition.Rogaine is not null && course.Points.Any(point =>
                (CourseControl.ParseCode(point.Name) ?? ExistingCode(point.Name)) is not int code || !scoredCodes.Contains(code));
            var row = new CourseImportRow(course, target, repeated, existingGroups.Contains(course.Name),
                SuggestName(course.Name, reserved), addsPoints, _relayState is not null && CoordinatesAlreadySaved(course));
            row.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(CourseImportRow.IsSelected))
                    UpdateMappings();
                else if (args.PropertyName is nameof(CourseImportRow.Choice) or nameof(CourseImportRow.NewName))
                    UpdateSummary();
            };
            _rows.Add(row);
            _bySource.Add(course, row);
        }

        Preview.ItemsSource = _rows;
        InitializeRelayMappings();
        CreateGroups.IsCheckedChanged += (_, _) =>
        {
            foreach (var row in _rows)
                row.SetGroupSelectionEnabled(ShouldCreateGroups);
            UpdateSummary();
        };
        UpdateMappings();
    }

    private bool ShouldCreateGroups => GroupOption.IsVisible && CreateGroups.IsChecked == true;
    private bool ShouldImportRelay => _relayState is not null && ImportRelayAssignments.IsChecked == true;

    private bool HasPendingActions => _rows.Any(row => row.IsSelected && row.CanChoose && row.Choice is null);

    private bool HasPendingMappings => _activeMappings.Any(mapping => mapping.Code is null);

    private IEnumerable<Course> SelectedMatchingCourses() => _rows.Where(row => row.IsSelected)
        .Select(row => row.MatchingCourse).OfType<Course>().DistinctBy(course => course.Id);

    private static string SuggestName(string name, HashSet<string> reserved)
    {
        var suggestion = $"{name} (імпорт)";
        for (var suffix = 2; !reserved.Add(suggestion); suffix++)
            suggestion = $"{name} (імпорт {suffix})";
        return suggestion;
    }

    private void UpdateMappings()
    {
        var names = SelectedPoints().Select(point => point.Name)
            .Where(name => CourseControl.ParseCode(name) is null).Distinct(StringComparer.Ordinal);
        _activeMappings = names.Select(name =>
        {
            if (!_mappings.TryGetValue(name, out var mapping))
            {
                mapping = new ControlCodeMapping(name, ExistingCode(name));
                mapping.PropertyChanged += (_, _) => UpdateSummary();
                _mappings.Add(name, mapping);
            }
            return mapping;
        }).ToArray();
        CodeMappings.ItemsSource = _activeMappings;
        MappingPanel.IsVisible = _activeMappings.Length > 0;
        UpdateSummary();
    }

    private IEnumerable<IofControl> SelectedPoints() =>
        _rows.Where(row => row.IsSelected && row.CanChoose).SelectMany(row => row.Course.Points);

    private int? ResolveCode(string name) => CourseControl.ParseCode(name) ?? _mappings.GetValueOrDefault(name)?.Code;

    private int? ExistingCode(string name)
    {
        var codes = _existingPoints.Where(point => point.Kind == "Control" && point.Name == name)
            .Select(point => point.Code).Distinct().Take(2).ToArray();
        return codes.Length == 1 ? codes[0] : null;
    }

    private bool CoordinatesAlreadySaved(IofCourse course) => course.Points.Concat(course.OtherPoints).All(point =>
        (point.Position is null && point.MapPosition is null) || _existingPoints.Any(existing =>
            existing.Name == point.Name && existing.Kind == point.Kind &&
            (point.Position is null || existing.Position == point.Position) &&
            (point.MapPosition is null || existing.MapPosition == point.MapPosition)));

    private void InitializeRelayMappings()
    {
        if (_relayState is not { } state)
            return;
        foreach (var family in _file.RelayAssignments.Select(row => row.Group).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var options = state.Groups.Select(group => new RelayCourseImportGroup(group.Id, group.Name)).ToList();
            var selected = options.FindIndex(group => string.Equals(group.Name, family, StringComparison.OrdinalIgnoreCase));
            if (selected < 0)
            {
                selected = options.Count;
                options.Add(new RelayCourseImportGroup(null, family));
            }
            var picker = RelayEditorDialog.Picker(options.Select(group => group.Id.HasValue ? group.Name : $"Створити «{group.Name}»").ToArray(),
                $"Група для «{family}»");
            picker.SelectedIndex = selected;
            _relayGroups.Add(family, (picker, options.ToArray()));
            RelayGroupMappings.Children.Add(RelayEditorDialog.Field($"{family} → група змагання", picker));
            picker.SelectionChanged += (_, _) => UpdateSummary();
        }
        ImportRelayAssignments.IsCheckedChanged += (_, _) => UpdateSummary();
    }

    private void UpdateRelayPreview()
    {
        RelayAssignmentsPanel.IsVisible = ShouldImportRelay;
        _relayPlan = [];
        _relayHasErrors = false;
        if (!ShouldImportRelay || _relayState is not { } state)
            return;

        _relayPlan = _file.RelayAssignments.Select(team =>
        {
            var choice = _relayGroups[team.Group];
            return new RelayCourseImportTeam(team.Bib, choice.Options[choice.Picker.SelectedIndex],
                team.Legs.Select(leg => _bySource[leg].RelayDestination ?? "").ToArray());
        }).ToArray();
        var destinations = new Dictionary<string, long?>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in _rows)
            if (row.RelayDestination is { } name)
                destinations.TryAdd(name, row.RelayDestinationId);
        var review = EventStore.ReviewRelayCourseImport(state, _relayPlan, destinations);
        RelayAssignmentsPreview.ItemsSource = review;
        _relayHasErrors = review.Any(row => row.IsError) || _file.RelayAssignmentErrors.Count > 0;
        RelaySummary.Text = $"Номерів команд · {_relayPlan.Length}   Призначень етапів · {_relayPlan.Sum(row => row.Courses.Count)}";
        RelayErrors.IsVisible = _file.RelayAssignmentErrors.Count > 0;
        RelayErrors.Text = string.Join("\n", _file.RelayAssignmentErrors.Take(5)) +
            (_file.RelayAssignmentErrors.Count > 5 ? $"\nІ ще {_file.RelayAssignmentErrors.Count - 5} помилок." : "");
    }

    private void ShowDuplicateCodes()
    {
        var points = _existingPoints.Where(point => point.Kind == "Control").ToList();
        var selectedCodes = new HashSet<int>();
        foreach (var source in SelectedPoints())
        {
            if (ResolveCode(source.Name) is not { } code)
                continue;
            selectedCodes.Add(code);
            var incoming = source.ToPoint(code);
            var existing = points.FindIndex(point => point.CanMerge(incoming));
            if (existing < 0)
                points.Add(incoming);
            else
                points[existing] = points[existing] with
                {
                    Position = points[existing].Position ?? incoming.Position,
                    MapPosition = points[existing].MapPosition ?? incoming.MapPosition
                };
        }

        var duplicates = points.Where(point => point.Code is { } code && selectedCodes.Contains(code))
            .GroupBy(point => point.Code!.Value).Where(group => group.Count() > 1).OrderBy(group => group.Key)
            .Select(group => $"{group.Key} — {string.Join(", ", group.Select(point => point.Name))}").ToArray();
        DuplicateCodes.IsVisible = duplicates.Length > 0;
        DuplicateCodes.Text = duplicates.Length > 0 ? $"Однакові коди станцій у різних КП:\n{string.Join('\n', duplicates)}" : "";
    }

    private void UpdateSummary()
    {
        var replace = _rows.Count(row => row.IsReplacing);
        var selected = _rows.Count(row => row.CanSelect && row.IsSelected);
        var add = _rows.Count(row => row.IsSelected && row.Choice?.Action is CourseImportAction.Add or CourseImportAction.Rename);
        ImportSummary.Text = $"Вибрано: {selected} із {_rows.Count} · Додати: {add} · Замінити: {replace}";
        MappingHint.IsVisible = HasPendingMappings;
        foreach (var row in _rows)
            row.ShowCodes(ResolveCode);
        ShowDuplicateCodes();
        UpdateRelayPreview();
        ImportButton.IsEnabled = !HasPendingActions && !HasPendingMappings && !_relayHasErrors
            && (add + replace > 0 || _relayPlan.Length > 0 || ShouldCreateGroups && SelectedMatchingCourses().Any());
        ImportError.IsVisible = false;
    }

    private void Import(object? sender, RoutedEventArgs args)
    {
        if (HasPendingActions || HasPendingMappings || _relayHasErrors)
            return;

        var changes = _rows.Select(row => row.GetChange(ResolveCode)).OfType<CourseImportChange>().ToArray();
        var createGroups = ShouldCreateGroups;
        var matches = createGroups ? SelectedMatchingCourses().ToArray() : [];
        if (changes.Length == 0 && matches.Length == 0 && _relayPlan.Length == 0)
            return;

        try
        {
            var relay = _relayPlan.Length == 0 ? null : new RelayCourseImportPlan(_relayPlan, _relayState!.Reservations,
                _file.RelayAssignments.SelectMany(team => team.Legs).Select(course => _bySource[course].RelayMatchingCourse)
                    .OfType<Course>().DistinctBy(course => course.Id).ToArray());
            Close(_store.ImportCourses(_eventId, changes, createGroups, matches, relay));
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            ImportError.Text = error.Message;
            ImportError.IsVisible = true;
        }
    }

    private void Cancel(object? sender, RoutedEventArgs args) => Close();
}
