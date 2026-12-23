using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class CourseDialog : Window
{
    private readonly EventStore _store;
    private readonly long _eventId;
    private readonly Course? _course;
    private readonly bool _copy;
    private readonly int? _defaultRogaineLimitMinutes;

    public CourseDialog(EventStore store, long eventId, Course? course = null, bool copy = false, int? defaultRogaineLimitMinutes = null)
    {
        _store = store;
        _eventId = eventId;
        _course = course;
        _copy = copy;
        _defaultRogaineLimitMinutes = defaultRogaineLimitMinutes;
        InitializeComponent();
        if (defaultRogaineLimitMinutes is int defaultLimit)
        {
            ControlsLabel.Text = "Коди КП, за які нараховуються бали";
            RogaineLimitPanel.IsVisible = true;
            RogaineLimitInput.PlaceholderText = $"Загальний · {defaultLimit} хв";
            RogaineLimitInput.Text = course?.RogaineLimitMinutes?.ToString(CultureInfo.InvariantCulture);
        }

        Title = course is null ? "Нова дистанція" : copy ? "Копія дистанції" : "Редагування дистанції";
        SaveButton.Content = course is null ? "Додати" : copy ? "Створити копію" : "Зберегти";
        Groups.IsVisible = course is not null;
        if (course is not null)
        {
            NameInput.Text = copy ? SetupCopyName.Suggest(course.Name, store.GetCourses(eventId).Select(item => item.Name)) : course.Name;
            ControlsInput.Text = course.Controls;
            if (copy)
            {
                Groups.Text = "Копію можна призначити групі після збереження.";
            }
            else
            {
                var groupNames = string.Join(", ", store.GetClasses(eventId).Where(group => group.CourseId == course.Id).Select(group => group.Name));
                Groups.Text = groupNames.Length > 0 ? $"Цю дистанцію використовують групи: {groupNames}."
                    : "Дистанцію ще не призначено групам.";
            }
        }
        Opened += (_, _) => NameInput.Focus();
    }

    internal long? SavedCourseId { get; private set; }

    private void Save(object? sender, RoutedEventArgs e)
    {
        try
        {
            var name = NameInput.Text ?? "";
            var controls = ControlsInput.Text ?? "";
            var settings = _defaultRogaineLimitMinutes.HasValue ? new RogaineCourseSettings(ReadRogaineLimit()) : null;
            if (_course is null)
                SavedCourseId = _store.AddCourse(_eventId, name, controls, settings);
            else if (_copy)
                SavedCourseId = _store.CopyCourse(_eventId, _course.Id, name, controls, settings);
            else
            {
                _store.UpdateCourse(_eventId, _course.Id, name, controls, settings);
                SavedCourseId = _course.Id;
            }
            Close(true);
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            Error.Text = error.Message;
            Error.IsVisible = true;
        }
    }

    private int? ReadRogaineLimit()
    {
        if (string.IsNullOrWhiteSpace(RogaineLimitInput.Text))
            return null;
        if (int.TryParse(RogaineLimitInput.Text, out var limit) && limit is >= 1 and <= RogaineRules.MaxLimitMinutes)
            return limit;
        RogaineLimitInput.Focus();
        throw new RegistrationException($"Ліміт часу має бути цілим числом від 1 до {RogaineRules.MaxLimitMinutes} хвилин.");
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close(false);
}
