using Avalonia.Controls;
using Avalonia.Interactivity;
using PunchDesk.Data;
using PunchDesk.Reports;

namespace PunchDesk.Views;

internal sealed record IndividualScoringPreview(string Group, string Name, int? Place, string? Time, int? Before, int? After);
internal sealed record TeamScoringPreview(string Category, string Club, int? BeforePlace, int? AfterPlace,
    long? Before, long? After, string Counted);

public partial class ScoringPreviewDialog : Window
{
    internal ScoringPreviewDialog(EventStore store, long eventId, AppliedScoringRules rules)
    {
        InitializeComponent();
        var (before, after) = store.CompareScoring(eventId, rules)
            ?? throw new RegistrationException("Результати змагання недоступні.");
        var oldRows = before.Groups.SelectMany(group => group.Rows).ToDictionary(row => row.ParticipantId);
        var currentRows = after.Groups.SelectMany(group => group.Rows).ToDictionary(row => row.ParticipantId);
        Individuals.ItemsSource = after.Groups.SelectMany(group => group.Rows.Select(row => new IndividualScoringPreview(
            group.Name, row.Name, row.Place, StageResultsReport.FormatDuration(row.Elapsed),
            oldRows.GetValueOrDefault(row.ParticipantId)?.Points, row.Points))).ToArray();

        var oldTeams = TeamRows(before);
        var newTeams = TeamRows(after);
        Teams.ItemsSource = oldTeams.Keys.Union(newTeams.Keys).Select(key =>
        {
            var old = oldTeams.GetValueOrDefault(key);
            var current = newTeams.GetValueOrDefault(key);
            var counted = current?.CountedParticipantIds?.Select(id =>
                $"{currentRows[id].Name} ({currentRows[id].Points})");
            return new TeamScoringPreview(key.Category, key.Club, old?.Place, current?.Place,
                old?.Points, current?.Points, counted is null ? "" : string.Join(", ", counted));
        }).ToArray();
        Summary.Text = currentRows.Count == 0 ? "На активному етапі ще немає зчиток."
            : $"Індивідуальні бали · {rules.Individual?.Name ?? "Без балів"}    Командний залік · {rules.Team?.Name ?? "Вимкнено"}";
        var warnings = new List<string>();
        if (after.ScoringError is { } error)
            warnings.Add(error);
        if (rules.Team is { } team)
        {
            var overrides = store.GetScoringCategories(eventId, team.Id);
            var unmatched = store.GetClasses(eventId).Where(group =>
            {
                var choice = overrides.GetValueOrDefault(group.Id) ?? BuiltInScoringRules.LegacyCategory(team, group.TeamCategory);
                return choice != ScoringCategory.Excluded && team.Team!.Resolve(group.Name, choice) is null;
            }).Select(group => group.Name).ToArray();
            if (unmatched.Length > 0)
                warnings.Add($"Без однозначної категорії · {string.Join(", ", unmatched)}");
        }
        Warnings.Text = string.Join(Environment.NewLine, warnings);
        Warnings.IsVisible = warnings.Count > 0;
    }

    private static Dictionary<(string Category, string Club), TeamResult> TeamRows(ResultSnapshot snapshot) => TeamResults.Build(snapshot)
        .SelectMany(group => group.Teams.Select(team => ((group.Name, team.Name), team))).ToDictionary(row => row.Item1, row => row.team);

    private void ClosePreview(object? sender, RoutedEventArgs e) => Close();
}
