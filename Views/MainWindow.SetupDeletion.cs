using Avalonia.Controls;
using Avalonia.Interactivity;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class MainWindow
{
    private async void DeleteRaceClass(object? sender, RoutedEventArgs e) => await ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition || SelectedRaceClass is not { } group)
            return;

        var preview = _store.GetClassRemoval(competition.Id, group.Id);
        var title = "Видалити групу";
        var prompt = $"Видалити групу «{preview.Group.Name}»?";
        if (preview.ReservedRelayNumbers > 0)
            prompt += $" Також буде видалено призначення карт для {preview.ReservedRelayNumbers} номерів команд.";
        RaceClass? destination = null;
        if (preview.ActiveParticipants + preview.ArchivedParticipants > 0)
        {
            var counts = $"Учасників у групі: {preview.ActiveParticipants}. В архіві: {preview.ArchivedParticipants}.";
            var affectedStages = _stages.Count > 1 ? " Учасники перейдуть до нової групи на всіх етапах." : "";
            var candidates = _store.GetClasses(competition.Id).Where(item => item.Id != group.Id).ToArray();
            if (candidates.Length == 0)
                throw new RegistrationException($"{counts} Створіть іншу групу, щоб перенести учасників.");

            var confirmation = new ReadoutConfirmationDialog(title,
                $"{prompt}\n\n{counts}{affectedStages} Якщо нова група має іншу дистанцію, звірку і результати буде перераховано.",
                "Перенести й видалити", "Нова група", candidates.Select(item => $"{item.Name} · {item.CourseName}").ToArray());
            if (!await confirmation.ShowDialog<bool>(this) || confirmation.DestinationIndex < 0 || _event?.Id != competition.Id)
                return;
            destination = candidates[confirmation.DestinationIndex];
        }
        else if (!await new ReadoutConfirmationDialog(title, prompt, "Видалити").ShowDialog<bool>(this) || _event?.Id != competition.Id)
        {
            return;
        }

        _store.DeleteClass(competition.Id, preview, destination);
        RefreshParticipants(competition.Id);
        RefreshSetup(competition.Id, selectedClass: destination?.Id);
    });

    private async void DeleteCourse(object? sender, RoutedEventArgs e) => await ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition || SelectedCourse is not { } course)
            return;

        var preview = _store.GetCourseRemoval(competition.Id, course.Id);
        var groupNames = string.Join(", ", preview.Groups.Select(group => group.Name));
        if (preview.HasReadouts)
            throw new RegistrationException($"Дистанцію «{preview.Course.Name}» використовують групи {groupNames}. Є зчитки, звірка яких залежить від цієї дистанції.");

        var title = "Видалити дистанцію";
        var prompt = $"Видалити дистанцію «{preview.Course.Name}»?";
        Course? destination = null;
        if (preview.Groups.Count > 0)
        {
            var candidates = _store.GetCourses(competition.Id).Where(item => item.Id != course.Id).ToArray();
            if (candidates.Length == 0)
                throw new RegistrationException($"Дистанцію використовують групи {groupNames}. Створіть іншу дистанцію для цих груп.");

            var confirmation = new ReadoutConfirmationDialog(title, $"{prompt}\n\nНова дистанція буде призначена групам {groupNames}.",
                "Переприв’язати й видалити", "Нова дистанція", candidates.Select(item => item.DisplayName).ToArray());
            if (!await confirmation.ShowDialog<bool>(this) || confirmation.DestinationIndex < 0 || _event?.Id != competition.Id)
                return;
            destination = candidates[confirmation.DestinationIndex];
        }
        else if (!await new ReadoutConfirmationDialog(title, prompt, "Видалити").ShowDialog<bool>(this) || _event?.Id != competition.Id)
        {
            return;
        }

        _store.DeleteCourse(competition.Id, preview, destination);
        RefreshSetup(competition.Id, selectedCourse: destination?.Id);
    });

    private async void DeleteControlPoint(object? sender, RoutedEventArgs e) => await ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition || ControlPointsGrid.SelectedItem is not ControlPoint point)
            return;

        var preview = _store.GetControlPointRemoval(competition.Id, point.Id);
        if (preview.Courses.Count > 0 || preview.ReadoutCount > 0)
        {
            var dependency = preview.Courses.Count > 0 ? $" Дистанції: {string.Join(", ", preview.Courses)}." : "";
            var readouts = preview.ReadoutCount > 0 ? $" Зчитки з цим кодом: {preview.ReadoutCount}." : "";
            throw new RegistrationException($"КП «{preview.Point.Name}» використовується.{dependency}{readouts}");
        }

        var confirmation = new ReadoutConfirmationDialog("Видалити КП", $"Видалити КП «{preview.Point.Name}»?", "Видалити");
        if (!await confirmation.ShowDialog<bool>(this) || _event?.Id != competition.Id)
            return;

        _store.DeleteControlPoint(competition.Id, preview.Point);
        RefreshControlPoints(competition.Id);
    });
}
