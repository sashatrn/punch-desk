using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class MainWindow : Window
{
    private readonly EventStore _store;
    private Competition? _event;
    private IReadOnlyList<RaceClass> _classes = [];
    private bool _dialogOpen;

    public MainWindow(EventStore store)
    {
        _store = store;
        InitializeComponent();
        AddHandler(KeyDownEvent, OnPasteShortcut, RoutingStrategies.Tunnel);
        RefreshCompetitions();
    }

    private void RefreshCompetitions(long? select = null)
    {
        var events = _store.GetCompetitions();
        CompetitionList.ItemsSource = events;
        CompetitionList.SelectedItem = events.FirstOrDefault(item => item.Id == select) ?? events.FirstOrDefault();
        if (events.Count == 0)
            EventTitle.Text = "Змагання";
    }

    private void CompetitionChanged(object? sender, SelectionChangedEventArgs e)
    {
        var selected = CompetitionList.SelectedItem as Competition;
        if (_event?.Id != selected?.Id)
        {
            CourseName.Clear();
            ControlCodes.Clear();
            ClassName.Clear();
        }

        _event = null;
        Workspace.IsVisible = false;
        EmptyEvent.IsVisible = selected is null;
        EventTitle.Text = selected?.Name ?? "Змагання";
        EventDate.Text = selected?.DisplayDate ?? "";
        if (selected is null)
            return;

        if (Run(() =>
        {
            RefreshSetup(selected.Id);
            RefreshParticipants(selected.Id);
            Workspace.SelectedItem = _classes.Count == 0 ? SetupTab : ParticipantsTab;
        }))
        {
            _event = selected;
            Workspace.IsVisible = true;
        }
    }

    private void RefreshSetup(long eventId, long? selectedCourse = null)
    {
        var courses = _store.GetCourses(eventId);
        _classes = _store.GetClasses(eventId);
        CourseList.ItemsSource = courses;
        ClassCourse.ItemsSource = courses;
        ClassCourse.SelectedItem = courses.FirstOrDefault(course => course.Id == selectedCourse) ?? courses.FirstOrDefault();
        ClassList.ItemsSource = _classes;
        AddParticipantButton.IsEnabled = PasteButton.IsEnabled = _classes.Count > 0;
        ParticipantsHint.Text = _classes.Count == 0
            ? "Спочатку додайте групу й дистанцію."
            : "Подвійне клацання відкриває клітинку для редагування. Enter зберігає зміну.";
    }

    private void RefreshParticipants(long eventId, long? select = null)
    {
        var participants = _store.GetParticipants(eventId);
        ParticipantsGrid.ItemsSource = participants;
        if (participants.FirstOrDefault(participant => participant.Id == select) is { } selected)
            ParticipantsGrid.SelectedItem = selected;
        ParticipantCount.Text = $"Учасників: {participants.Count}";
    }

    private async void CreateCompetition(object? sender, RoutedEventArgs e)
    {
        await ShowRegistrationDialog(async () =>
        {
            var dialog = new CompetitionDialog(_store);
            var id = await dialog.ShowDialog<long?>(this);
            if (id.HasValue)
                RefreshCompetitions(id);
        });
    }

    private void CreateCourse(object? sender, RoutedEventArgs e)
    {
        if (_event is not { } race)
            return;

        Run(() =>
        {
            _store.AddCourse(race.Id, CourseName.Text ?? "", ControlCodes.Text ?? "");
            CourseName.Clear();
            ControlCodes.Clear();
            RefreshSetup(race.Id);
            CourseName.Focus();
        });
    }

    private void CreateRaceClass(object? sender, RoutedEventArgs e)
    {
        if (_event is not { } race)
            return;

        Run(() =>
        {
            if (ClassCourse.SelectedItem is not Course course)
                throw new RegistrationException("Спочатку створіть і виберіть дистанцію для групи.");

            _store.AddClass(race.Id, ClassName.Text ?? "", course.Id);
            ClassName.Clear();
            RefreshSetup(race.Id, course.Id);
            ClassName.Focus();
        });
    }

    private async void EditCourse(object? sender, RoutedEventArgs e) => await ShowCourseDialog(sender, copy: false);

    private async void CopyCourse(object? sender, RoutedEventArgs e) => await ShowCourseDialog(sender, copy: true);

    private async Task ShowCourseDialog(object? sender, bool copy)
    {
        if (_event is not { } race || sender is not Button { DataContext: Course course })
            return;

        await ShowRegistrationDialog(async () =>
        {
            var selectedCourse = (ClassCourse.SelectedItem as Course)?.Id;
            var dialog = new CourseDialog(_store, race.Id, course, copy);
            if (await dialog.ShowDialog<bool>(this))
                RefreshSetup(race.Id, selectedCourse);
        });
    }

    private async void EditRaceClass(object? sender, RoutedEventArgs e)
    {
        if (_event is not { } race || sender is not Button { DataContext: RaceClass raceClass })
            return;

        await ShowRegistrationDialog(async () =>
        {
            var selectedCourse = (ClassCourse.SelectedItem as Course)?.Id;
            var dialog = new RaceClassDialog(_store, race.Id, raceClass);
            if (await dialog.ShowDialog<bool>(this))
            {
                RefreshSetup(race.Id, selectedCourse);
                RefreshParticipants(race.Id);
            }
        });
    }

    private async void CreateParticipant(object? sender, RoutedEventArgs e)
    {
        if (_event is not { } race || _classes.Count == 0)
            return;

        await ShowRegistrationDialog(async () =>
        {
            if (await new ParticipantDialog(_store, race.Id, _classes).ShowDialog<bool>(this))
                RefreshParticipants(race.Id);
        });
    }

    private async void PasteParticipants(object? sender, RoutedEventArgs e) => await PasteFromClipboard();

    private async void OnPasteShortcut(object? sender, KeyEventArgs e)
    {
        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (_event is null || Workspace.SelectedItem != ParticipantsTab || e.Key != Key.V || e.KeyModifiers != modifier ||
            e.Source is TextBox)
            return;

        e.Handled = true;
        await PasteFromClipboard();
    }

    private async Task PasteFromClipboard()
    {
        if (_event is not { } race || _classes.Count == 0)
            return;

        await ShowRegistrationDialog(async () =>
        {
            var text = Clipboard is { } clipboard ? await clipboard.TryGetTextAsync() : null;
            if (_event?.Id != race.Id)
                return;

            if (string.IsNullOrWhiteSpace(text))
                throw new RegistrationException("У буфері обміну немає тексту. Скопіюйте клітинки з Excel або Google Sheets.");

            var dialog = new ImportDialog(_store, race.Id, ClipboardTable.Parse(text));
            if (await dialog.ShowDialog<bool>(this))
                RefreshParticipants(race.Id);
        });
    }

    private void ParticipantEdited(object? sender, DataGridCellEditEndedEventArgs e)
    {
        if (_event is not { } race || e.EditAction != DataGridEditAction.Commit || e.Row.DataContext is not ParticipantRow row)
            return;

        var saved = Run(() => _store.UpdateParticipant(race.Id, row));
        Dispatcher.UIThread.Post(() =>
        {
            if (_event?.Id != race.Id)
                return;

            try
            {
                RefreshParticipants(race.Id, row.Id);
            }
            catch (SqliteException error)
            {
                if (saved)
                    ShowError($"Зміну збережено, але таблицю не вдалося оновити. {error.Message}");
            }
        });
    }

    private bool Run(Action action)
    {
        try
        {
            ShowError(null);
            action();
            return true;
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            ShowError(error.Message);
            return false;
        }
    }

    private async Task ShowRegistrationDialog(Func<Task> action)
    {
        if (_dialogOpen)
            return;

        _dialogOpen = true;
        try
        {
            ShowError(null);
            await action();
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            ShowError(error.Message);
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    private void ShowError(string? message)
    {
        Status.Text = message ?? "";
        Status.IsVisible = message is not null;
    }
}
