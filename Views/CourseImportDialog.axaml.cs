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
    private readonly Dictionary<string, ControlCodeMapping> _mappings = new(StringComparer.Ordinal);
    private ControlCodeMapping[] _activeMappings = [];

    internal CourseImportDialog(EventStore store, Competition competition, string fileName, IofCourseFile file)
    {
        _store = store;
        _eventId = competition.Id;
        InitializeComponent();
        ImportSource.Text = $"{fileName} → {competition.DisplayName}";
        GroupOption.IsVisible = !file.HasClassAssignments;

        var targets = store.GetCourseImportTargets(competition.Id)
            .ToDictionary(item => item.Course.Name, StringComparer.OrdinalIgnoreCase);
        var existingGroups = store.GetClasses(competition.Id).Select(group => group.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reserved = targets.Keys.Concat(file.Courses.Select(course => course.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var course in file.Courses)
        {
            targets.TryGetValue(course.Name, out var target);
            var repeated = course.Issue is null && !seen.Add(course.Name);
            var row = new CourseImportRow(course, target, repeated, existingGroups.Contains(course.Name),
                SuggestName(course.Name, reserved));
            row.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(CourseImportRow.IsSelected))
                    UpdateMappings();
                else if (args.PropertyName == nameof(CourseImportRow.Choice))
                    UpdateSummary();
            };
            _rows.Add(row);
        }

        Preview.ItemsSource = _rows;
        CreateGroups.IsCheckedChanged += (_, _) =>
        {
            foreach (var row in _rows)
                row.SetGroupSelectionEnabled(ShouldCreateGroups);
            UpdateSummary();
        };
        UpdateMappings();
    }

    private bool ShouldCreateGroups => GroupOption.IsVisible && CreateGroups.IsChecked == true;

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
        var names = _rows.Where(row => row.IsSelected && row.CanChoose).SelectMany(row => row.Course.ControlNames)
            .Where(name => CourseControl.ParseCode(name) is null).Distinct(StringComparer.Ordinal);
        _activeMappings = names.Select(name =>
        {
            if (!_mappings.TryGetValue(name, out var mapping))
            {
                mapping = new ControlCodeMapping(name);
                mapping.PropertyChanged += (_, _) => UpdateSummary();
                _mappings.Add(name, mapping);
            }
            return mapping;
        }).ToArray();
        CodeMappings.ItemsSource = _activeMappings;
        MappingPanel.IsVisible = _activeMappings.Length > 0;
        UpdateSummary();
    }

    private void ApplySuggestedCodes(object? sender, RoutedEventArgs args)
    {
        foreach (var mapping in _activeMappings.Where(mapping => string.IsNullOrWhiteSpace(mapping.CodeText) && mapping.Suggestion is not null))
            mapping.CodeText = mapping.Suggestion;
    }

    private void UpdateSummary()
    {
        var replace = _rows.Count(row => row.IsReplacing);
        var selected = _rows.Count(row => row.CanSelect && row.IsSelected);
        var add = _rows.Count(row => row.IsSelected && row.Choice?.Action is CourseImportAction.Add or CourseImportAction.Rename);
        ImportSummary.Text = $"Вибрано: {selected} із {_rows.Count} · Додати: {add} · Замінити: {replace}";
        UseSuggestions.IsEnabled = _activeMappings.Any(mapping => string.IsNullOrWhiteSpace(mapping.CodeText) && mapping.Suggestion is not null);
        MappingHint.IsVisible = HasPendingMappings;
        ImportButton.IsEnabled = !HasPendingActions && !HasPendingMappings
            && (add + replace > 0 || ShouldCreateGroups && SelectedMatchingCourses().Any());
        ImportError.IsVisible = false;
    }

    private void Import(object? sender, RoutedEventArgs args)
    {
        if (HasPendingActions || HasPendingMappings)
            return;

        var stationCodes = _activeMappings.ToDictionary(mapping => mapping.Name, mapping => mapping.Code!.Value, StringComparer.Ordinal);
        var changes = _rows.Select(row => row.GetChange(stationCodes)).OfType<CourseImportChange>().ToArray();
        var createGroups = ShouldCreateGroups;
        var matches = createGroups ? SelectedMatchingCourses().ToArray() : [];
        if (changes.Length == 0 && matches.Length == 0)
            return;

        try
        {
            Close(_store.ImportCourses(_eventId, changes, createGroups, matches));
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            ImportError.Text = error.Message;
            ImportError.IsVisible = true;
        }
    }

    private void Cancel(object? sender, RoutedEventArgs args) => Close();
}
