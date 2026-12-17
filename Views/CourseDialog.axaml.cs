using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class CourseDialog : Window
{
    private readonly EventStore _store;
    private readonly long _eventId;
    private readonly Course _course;
    private readonly bool _copy;

    public CourseDialog(EventStore store, long eventId, Course course, bool copy)
    {
        _store = store;
        _eventId = eventId;
        _course = course;
        _copy = copy;
        InitializeComponent();

        Title = copy ? "Копія дистанції" : "Редагування дистанції";
        SaveButton.Content = copy ? "Створити копію" : "Зберегти";
        NameInput.Text = copy ? CopyName(course.Name, store.GetCourses(eventId)) : course.Name;
        ControlsInput.Text = course.Controls;
        if (copy)
        {
            Groups.Text = "Копію можна призначити групі після збереження.";
        }
        else
        {
            var groups = store.GetClasses(eventId).Where(group => group.CourseId == course.Id).Select(group => group.Name);
            var groupNames = string.Join(", ", groups);
            Groups.Text = groupNames.Length > 0 ? $"Цю дистанцію використовують групи: {groupNames}."
                : "Дистанцію ще не призначено групам.";
        }
        Opened += (_, _) => NameInput.Focus();
    }

    private static string CopyName(string name, IReadOnlyList<Course> courses)
    {
        var taken = courses.Select(course => course.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidate = $"{name} (копія)";
        for (var number = 2; taken.Contains(candidate); number++)
            candidate = $"{name} (копія {number})";

        return candidate;
    }

    private void Save(object? sender, RoutedEventArgs e)
    {
        try
        {
            var name = NameInput.Text ?? "";
            var controls = ControlsInput.Text ?? "";
            if (_copy)
                _store.CopyCourse(_eventId, _course.Id, name, controls);
            else
                _store.UpdateCourse(_eventId, _course.Id, name, controls);
            Close(true);
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            Error.Text = error.Message;
            Error.IsVisible = true;
        }
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close(false);
}
