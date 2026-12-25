using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class RaceClassDialog : Window
{
    private static readonly TeamCategory[] Categories =
    [
        TeamCategory.Automatic, TeamCategory.SchoolJunior, TeamCategory.SchoolSenior,
        TeamCategory.MilitaryAcademies, TeamCategory.MilitaryArmedForces, TeamCategory.MilitaryOverall, TeamCategory.Excluded
    ];

    private readonly EventStore _store;
    private readonly long _eventId;
    private readonly RaceClass? _raceClass;
    private readonly bool _copy;
    private readonly TeamScoring _teamScoring;
    private readonly ScoringRule? _rule;
    private readonly ScoringCategory[] _ruleCategories = [];

    public RaceClassDialog(EventStore store, long eventId, RaceClass? raceClass = null, bool copy = false,
        TeamScoring teamScoring = TeamScoring.None, long? defaultCourseId = null)
    {
        _store = store;
        _eventId = eventId;
        _raceClass = raceClass;
        _copy = copy;
        _teamScoring = teamScoring;
        _rule = store.GetAppliedScoringRules(eventId)?.Team;
        InitializeComponent();

        var reservations = raceClass is not null && !copy
            ? store.GetRelayCourseReservations(eventId).Where(row => row.GroupId == raceClass.Id).ToArray() : [];
        Title = raceClass is null ? "Нова група" : copy ? "Копія групи" : "Редагування групи";
        SaveButton.Content = raceClass is null ? "Додати" : copy ? "Створити копію" : "Зберегти";
        NameInput.Text = copy && raceClass is not null
            ? SetupCopyName.Suggest(raceClass.Name, store.GetClasses(eventId).Select(group => group.Name)) : raceClass?.Name;
        CourseSettings.IsVisible = reservations.Length == 0;
        if (CourseSettings.IsVisible)
        {
            var courses = store.GetCourses(eventId);
            CourseInput.ItemsSource = courses;
            CourseInput.SelectedItem = raceClass is null
                ? courses.FirstOrDefault(course => course.Id == defaultCourseId) ?? courses.FirstOrDefault()
                : courses.FirstOrDefault(course => course.Id == raceClass.CourseId);
        }
        else
        {
            var variants = reservations.SelectMany(reservation => reservation.CourseIds).Distinct().Count();
            RelayAssignmentSummary.Text = $"Варіантів · {variants}\nЗарезервованих № команд · {reservations.Length}";
            RelayAssignmentSummary.IsVisible = true;
        }
        if (raceClass is not null && !copy)
        {
            if (CourseSettings.IsVisible)
            {
                var count = store.GetParticipantCount(eventId, raceClass.Id);
                Impact.Text = $"Зміна дистанції застосовується до всієї групи. Учасників: {count}.";
            }
            TeamCategorySettings.IsVisible = true;
            if (_rule is { } rule)
            {
                _ruleCategories = [new(ScoringCategory.Automatic, "Автоматично"), ..rule.Team!.Categories,
                    new(ScoringCategory.Excluded, "Поза командним заліком")];
                var current = store.GetScoringCategories(eventId, rule.Id).GetValueOrDefault(raceClass.Id)
                    ?? BuiltInScoringRules.LegacyCategory(rule, raceClass.TeamCategory);
                TeamCategoryInput.ItemsSource = _ruleCategories.Select(category => category.Name).ToArray();
                TeamCategoryInput.SelectedIndex = Math.Max(0, Array.FindIndex(_ruleCategories, category => category.Id == current));
            }
            else
            {
                TeamCategoryInput.ItemsSource = Categories.Select(category =>
                {
                    var method = TeamResults.CategoryMethod(category);
                    var label = TeamResults.CategoryLabel(category);
                    return method == TeamScoring.None ? label : $"{TeamResults.MethodLabel(method)} · {label}";
                }).ToArray();
                TeamCategoryInput.SelectedIndex = Array.IndexOf(Categories, raceClass.TeamCategory);
            }
            NameInput.TextChanged += (_, _) => UpdateTeamCategoryHint();
            TeamCategoryInput.SelectionChanged += (_, _) => UpdateTeamCategoryHint();
            UpdateTeamCategoryHint();
        }
        Opened += (_, _) => NameInput.Focus();
    }

    internal long? SavedClassId { get; private set; }

    private void CourseChanged(object? sender, SelectionChangedEventArgs e) =>
        Impact.IsVisible = !_copy && _raceClass is not null && CourseInput.SelectedItem is Course course && course.Id != _raceClass.CourseId;

    private void UpdateTeamCategoryHint()
    {
        if (TeamCategoryInput.SelectedIndex < 0)
        {
            TeamCategoryHint.Text = null;
            return;
        }

        if (_rule is { } rule)
        {
            var selected = _ruleCategories[TeamCategoryInput.SelectedIndex];
            var resolved = rule.Team!.Resolve(NameInput.Text ?? "", selected.Id);
            TeamCategoryHint.Text = selected.Id switch
            {
                ScoringCategory.Excluded => "Результати групи залишаються в індивідуальному заліку.",
                ScoringCategory.Automatic when resolved is null => "За назвою групи категорія не визначилась.",
                ScoringCategory.Automatic => $"За назвою групи — {resolved!.Name}.",
                _ => $"Вибрано вручну — {selected.Name}."
            };
            return;
        }

        var category = Categories[TeamCategoryInput.SelectedIndex];
        TeamCategoryHint.Text = category == TeamCategory.Excluded
            ? "Результати групи залишаються в індивідуальному заліку."
            : _teamScoring == TeamScoring.None
                ? $"{DescribeMethod(TeamScoring.SideBySide)}\n{DescribeMethod(TeamScoring.Military)}"
                : Describe(_teamScoring);

        string DescribeMethod(TeamScoring method) => $"{TeamResults.MethodLabel(method)} · {Describe(method)}";

        string Describe(TeamScoring method)
        {
            var effective = TeamResults.ResolveCategory(method, NameInput.Text ?? "", category);
            var label = TeamResults.CategoryLabel(effective);
            return category == TeamCategory.Automatic ? $"За назвою групи — {label}."
                : TeamResults.CategoryMethod(category) == method ? $"Вибрано вручну — {label}."
                : $"Для цього методу діє автоматичний розподіл — {label}.";
        }
    }

    private void Save(object? sender, RoutedEventArgs e)
    {
        try
        {
            var courseId = CourseSettings.IsVisible ? (CourseInput.SelectedItem as Course)?.Id : null;
            if (CourseSettings.IsVisible && courseId is null)
                throw new RegistrationException("Виберіть дистанцію для групи.");

            if (_raceClass is null || _copy)
                SavedClassId = _store.AddClass(_eventId, NameInput.Text ?? "", courseId!.Value);
            else
            {
                if (TeamCategoryInput.SelectedIndex < 0)
                    throw new RegistrationException("Виберіть категорію командного заліку.");

                var index = TeamCategoryInput.SelectedIndex;
                if (_rule is { } rule)
                    _store.UpdateClass(_eventId, _raceClass.Id, NameInput.Text ?? "", courseId, null, (rule.Id, _ruleCategories[index].Id));
                else
                    _store.UpdateClass(_eventId, _raceClass.Id, NameInput.Text ?? "", courseId, Categories[index]);
                SavedClassId = _raceClass.Id;
            }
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
