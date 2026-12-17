using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

internal sealed class CourseControlInput(string name, string code)
{
    public string Name { get; set; } = name;
    public string Code { get; set; } = code;
}

public partial class CourseDialog : Window
{
    private readonly EventStore _store;
    private readonly long _eventId;
    private readonly Course _course;
    private readonly bool _copy;
    private readonly ObservableCollection<CourseControlInput> _namedControls = [];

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
        NamedControls.ItemsSource = _namedControls;
        if (course.ControlNames is not null)
            ShowNamedControls(course.GetControls());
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
            var controls = NamedControlEditor.IsVisible
                ? _namedControls.Select(row => new CourseControl(row.Name, CourseControl.ParseCode(row.Code)
                    ?? throw new RegistrationException($"Введіть цілий додатний код станції для КП «{row.Name}»."))).ToArray()
                : EventStore.ParseControls(ControlsInput.Text ?? "");
            if (_copy)
                _store.AddCourse(_eventId, name, controls);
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

    private void EditControlNames(object? sender, RoutedEventArgs e)
    {
        try
        {
            ShowNamedControls(EventStore.ParseControls(ControlsInput.Text ?? ""));
            Error.IsVisible = false;
        }
        catch (RegistrationException error)
        {
            Error.Text = error.Message;
            Error.IsVisible = true;
        }
    }

    private void ShowNamedControls(IEnumerable<CourseControl> controls)
    {
        foreach (var control in controls)
            _namedControls.Add(new CourseControlInput(control.Name, CourseControl.FormatCode(control.Code)));
        NumericControlEditor.IsVisible = false;
        NamedControlEditor.IsVisible = true;
    }

    private void AddControl(object? sender, RoutedEventArgs e) => _namedControls.Add(new CourseControlInput("", ""));

    private void RemoveControl(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: CourseControlInput row })
            _namedControls.Remove(row);
    }

    private void MoveControlUp(object? sender, RoutedEventArgs e) => MoveControl(sender, -1);

    private void MoveControlDown(object? sender, RoutedEventArgs e) => MoveControl(sender, 1);

    private void MoveControl(object? sender, int offset)
    {
        if (sender is Button { DataContext: CourseControlInput row })
        {
            var index = _namedControls.IndexOf(row);
            var destination = index + offset;
            if (index >= 0 && destination >= 0 && destination < _namedControls.Count)
                _namedControls.Move(index, destination);
        }
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close(false);
}
