using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class MainWindow
{
    private async void ImportCoursesXml(object? sender, RoutedEventArgs args) =>
        await ShowRegistrationDialog(async () =>
        {
            if (_event is not { } competition)
                return;

            CourseImportFeedback.IsVisible = false;
            try
            {
                var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Вибрати дистанції у форматі IOF XML 3.0",
                    FileTypeFilter =
                    [
                        new FilePickerFileType("IOF XML")
                        {
                            Patterns = ["*.xml"],
                            MimeTypes = ["application/xml", "text/xml"],
                            AppleUniformTypeIdentifiers = ["public.xml"]
                        }
                    ]
                });
                using var file = files.SingleOrDefault();
                if (file is null || _event?.Id != competition.Id)
                    return;

                IofCourseFile courseFile;
                await using (var source = await file.OpenReadAsync())
                    courseFile = await IofCourseImport.ReadAsync(source, isRogaine: competition.Rogaine is not null);

                if (_event?.Id != competition.Id)
                    return;

                var dialog = new CourseImportDialog(_store, competition, file.Name, courseFile);
                if (await dialog.ShowDialog<CourseImportResult?>(this) is { } result && _event?.Id == competition.Id)
                {
                    RefreshSetup(competition.Id);
                    var feedback = $"Додано дистанцій: {result.Added} · Замінено: {result.Replaced} · Додано груп: {result.GroupsAdded}";
                    if (result.GroupConflicts > 0)
                        feedback += $" · Збережено наявних прив’язок однойменних груп: {result.GroupConflicts}";
                    if (result.RelayReservations > 0)
                        feedback += $" · Номерів команд із розсіюванням: {result.RelayReservations}";
                    CourseImportFeedback.Text = feedback;
                    CourseImportFeedback.IsVisible = true;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                ShowError($"Не вдалося відкрити файл дистанцій. {error.Message}");
            }
        });
}
