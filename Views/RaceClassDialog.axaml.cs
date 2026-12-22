using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class RaceClassDialog : Window
{
    private readonly EventStore _store;
    private readonly long _eventId;
    private readonly RaceClass _raceClass;
    private readonly bool _copy;

    public RaceClassDialog(EventStore store, long eventId, RaceClass raceClass, bool copy = false)
    {
        _store = store;
        _eventId = eventId;
        _raceClass = raceClass;
        _copy = copy;
        InitializeComponent();

        var courses = store.GetCourses(eventId);
        Title = copy ? "Копія групи" : "Редагування групи";
        SaveButton.Content = copy ? "Створити копію" : "Зберегти";
        NameInput.Text = copy ? SetupCopyName.Suggest(raceClass.Name, store.GetClasses(eventId).Select(group => group.Name)) : raceClass.Name;
        CourseInput.ItemsSource = courses;
        CourseInput.SelectedItem = courses.FirstOrDefault(course => course.Id == raceClass.CourseId);
        if (!copy)
        {
            var count = store.GetParticipantCount(eventId, raceClass.Id);
            Impact.Text = $"Зміна дистанції застосовується до всієї групи. Учасників: {count}.";
        }
        Opened += (_, _) => NameInput.Focus();
    }

    private void CourseChanged(object? sender, SelectionChangedEventArgs e) =>
        Impact.IsVisible = !_copy && CourseInput.SelectedItem is Course course && course.Id != _raceClass.CourseId;

    private void Save(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (CourseInput.SelectedItem is not Course course)
                throw new RegistrationException("Виберіть дистанцію для групи.");

            if (_copy)
                _store.AddClass(_eventId, NameInput.Text ?? "", course.Id);
            else
                _store.UpdateClass(_eventId, _raceClass.Id, NameInput.Text ?? "", course.Id);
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
