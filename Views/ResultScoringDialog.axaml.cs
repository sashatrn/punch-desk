using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class ResultScoringDialog : Window
{
    private readonly EventStore _store;
    private readonly Competition _competition;
    private readonly bool _reviewLegacy;
    private ScoringRule?[] _individual = [];
    private ScoringRule?[] _team = [];
    private AppliedScoringRules? _reviewed;
    private bool _loading;

    internal ResultScoringDialog(EventStore store, Competition competition)
    {
        _store = store;
        _competition = competition;
        InitializeComponent();
        var applied = store.GetAppliedScoringRules(competition.Id);
        _reviewLegacy = applied is null && competition.TeamScoring != TeamScoring.None &&
            (competition.Scoring, competition.TeamScoring) is not
                ((ResultScoring.SideBySide, TeamScoring.SideBySide) or (ResultScoring.Military, TeamScoring.Military));
        Scoring.SelectionChanged += (_, _) => UpdateDescriptions();
        TeamMethod.SelectionChanged += (_, _) => UpdateDescriptions();
        LoadRules(applied ?? new AppliedScoringRules(BuiltInScoringRules.Individual(competition.Scoring),
            BuiltInScoringRules.Team(competition.TeamScoring)));
    }

    private AppliedScoringRules Selection => new(_individual.ElementAtOrDefault(Scoring.SelectedIndex),
        _team.ElementAtOrDefault(TeamMethod.SelectedIndex));

    private void LoadRules(AppliedScoringRules selected)
    {
        _loading = true;
        try
        {
            var library = _store.GetScoringLibrary().Select(entry => entry.Rule).Where(rule => rule.Rogaine is null).ToArray();
            _individual = Fill(Scoring, ScoringRuleType.Individual, "Без балів", selected.Individual);
            _team = Fill(TeamMethod, ScoringRuleType.Team, "Вимкнено", selected.Team);

            ScoringRule?[] Fill(ComboBox picker, ScoringRuleType type, string disabled, ScoringRule? active)
            {
                var rules = library.Where(rule => rule.Type == type).ToList();
                if (active is not null && rules.All(rule => rule.Source != active.Source))
                    rules.Add(active);
                var counts = rules.ToLookup(rule => rule.Name, StringComparer.OrdinalIgnoreCase);
                picker.ItemsSource = new[] { disabled }.Concat(rules.Select(rule =>
                    counts[rule.Name].Count() == 1 ? rule.Name
                    : rule.Source == active?.Source && library.All(entry => entry.Source != rule.Source)
                        ? $"{rule.Name} · збережена редакція" : $"{rule.Name} · {rule.Id}")).ToArray();
                picker.SelectedIndex = rules.FindIndex(rule => rule.Source == active?.Source) + 1;
                return [null, ..rules];
            }
        }
        finally
        {
            _loading = false;
        }
        UpdateDescriptions();
    }

    private void UpdateDescriptions()
    {
        if (_loading)
            return;
        var selected = Selection;
        ScoringDescription.Text = selected.Individual?.Description ?? "Місця у групі визначаються за часом проходження дистанції.";
        TeamDescription.Text = selected.Team?.Description ?? "Таблиця результатів містить лише індивідуальний залік.";
        var compatible = selected.Team is null || selected.Individual is not null;
        MigrationWarning.IsVisible = _reviewLegacy && _reviewed != selected;
        MigrationWarning.Text = "Змагання зараз має окрему командну шкалу. Перегляньте зміну балів і місць перед переходом.";
        ShowError(compatible ? null : "Для командного заліку виберіть правило індивідуальних балів.");
        PreviewScoring.IsEnabled = compatible;
        SaveScoring.IsEnabled = compatible && (!_reviewLegacy || _reviewed == selected);
    }

    private void ShowError(string? message)
    {
        SelectionError.Text = message;
        SelectionError.IsVisible = message is not null;
    }

    private async void ManageRules(object? sender, RoutedEventArgs e)
    {
        var selected = Selection;
        var library = new ScoringLibraryDialog(_store, _competition.Id, selected);
        await library.ShowDialog(this);
        LoadRules(selected);
    }

    private async void Preview(object? sender, RoutedEventArgs e)
    {
        try
        {
            var selected = Selection;
            await new ScoringPreviewDialog(_store, _competition.Id, selected).ShowDialog(this);
            _reviewed = selected;
            UpdateDescriptions();
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            ShowError(error.Message);
        }
    }

    private void Save(object? sender, RoutedEventArgs e)
    {
        if (!SaveScoring.IsEnabled)
            return;
        try
        {
            _store.ApplyScoringRules(_competition.Id, Selection);
            Close(true);
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            ShowError(error.Message);
        }
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close(false);
}
