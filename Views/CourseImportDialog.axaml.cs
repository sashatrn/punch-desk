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

    internal CourseImportDialog(EventStore store, Competition competition, string fileName, IReadOnlyList<IofCourse> courses)
    {
        _store = store;
        _eventId = competition.Id;
        InitializeComponent();
        ImportSource.Text = $"{fileName} → {competition.DisplayName}";

        var targets = store.GetCourseImportTargets(competition.Id)
            .ToDictionary(item => item.Course.Name, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reserved = targets.Keys.Concat(courses.Select(course => course.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var course in courses)
        {
            targets.TryGetValue(course.Name, out var target);
            var repeated = course.Issue is null && !seen.Add(course.Name);
            var row = new CourseImportRow(course, target, repeated, SuggestName(course.Name, reserved));
            row.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(CourseImportRow.Choice))
                    UpdateSummary();
            };
            _rows.Add(row);
        }

        Preview.ItemsSource = _rows;
        UpdateSummary();
    }

    private static string SuggestName(string name, HashSet<string> reserved)
    {
        var suggestion = $"{name} (імпорт)";
        for (var suffix = 2; !reserved.Add(suggestion); suffix++)
            suggestion = $"{name} (імпорт {suffix})";
        return suggestion;
    }

    private void UpdateSummary()
    {
        var replace = _rows.Count(row => row.IsReplacing);
        var selected = _rows.Count(row => row.IsSelected);
        ImportSummary.Text = $"Додати: {selected - replace} · Замінити: {replace} · Пропустити: {_rows.Count - selected}";
        ImportButton.IsEnabled = selected > 0;
        ImportError.IsVisible = false;
    }

    private void Import(object? sender, RoutedEventArgs args)
    {
        var changes = _rows.Select(row => row.GetChange()).OfType<CourseImportChange>().ToArray();
        if (changes.Length == 0)
            return;

        try
        {
            Close(_store.ImportCourses(_eventId, changes));
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            ImportError.Text = error.Message;
            ImportError.IsVisible = true;
        }
    }

    private void Cancel(object? sender, RoutedEventArgs args) => Close();
}
