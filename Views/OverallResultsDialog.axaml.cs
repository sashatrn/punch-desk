using Avalonia.Controls;
using Avalonia.Interactivity;
using PunchDesk.Data;
using PunchDesk.Reports;

namespace PunchDesk.Views;

public partial class OverallResultsDialog : Window
{
    private static readonly ResultScoring[] Methods =
        [ResultScoring.None, ResultScoring.ThousandPoints, ResultScoring.SideBySide, ResultScoring.Military];
    private readonly OverallStageChoice[] _stages;
    private readonly (ResultScoring Method, ScoringRule? Rule, string Label)[] _methods;

    public OverallResultsDialog() : this(new OverallResultsSettings(ResultScoring.None, []))
    {
    }

    internal OverallResultsDialog(OverallResultsSettings settings, IReadOnlyList<ScoringLibraryEntry>? library = null)
    {
        InitializeComponent();
        var custom = library?.Where(entry => !entry.BuiltIn && entry.Rule.Individual is not null).Select(entry => entry.Rule).ToList() ?? [];
        if (settings.Rule is { } applied && custom.All(rule => rule.Source != applied.Source))
            custom.Add(applied);
        _methods = [..Methods.Select(method => (method, (ScoringRule?)null, OverallResultsReport.MethodLabel(method))),
            ..custom.Select(rule => (ResultScoring.None, (ScoringRule?)rule, $"Сума балів · {rule.Name}"))];
        _stages = settings.Stages.Select(stage => new OverallStageChoice(stage)).ToArray();
        StageChoices.ItemsSource = _stages;
        Method.ItemsSource = _methods.Select(method => method.Label).ToArray();
        Method.SelectionChanged += (_, _) => UpdateDescription();
        Method.SelectedIndex = settings.Rule is { } selected ? Array.FindIndex(_methods, method => method.Rule?.Source == selected.Source)
            : Array.IndexOf(Methods, settings.Scoring);
    }

    private void UpdateDescription()
    {
        MethodDescription.Text = Method.SelectedIndex == 0
            ? "Місце визначається за сумою часу. Для місця потрібен результат OK на кожному вибраному етапі."
            : "Бали нараховуються в межах групи за кожен вибраний етап. Для місця достатньо одного результату OK. Решта етапів дають 0 балів.";
    }

    private void StageSelectionChanged(object? sender, RoutedEventArgs e) => SelectionError.IsVisible = false;

    private void Save(object? sender, RoutedEventArgs e)
    {
        if (!_stages.Any(stage => stage.Included))
        {
            SelectionError.IsVisible = true;
            return;
        }
        if (Method.SelectedIndex >= 0)
        {
            var method = _methods[Method.SelectedIndex];
            Close(new OverallResultsSettings(method.Method, _stages.Select(stage => stage.ToSetting()).ToArray()) { Rule = method.Rule });
        }
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close();
}

internal sealed class OverallStageChoice(OverallStage stage)
{
    public string Label => stage.Stage.DisplayName;
    public string CompletionLabel => $"{Label} завершено";
    public bool Included { get; set; } = stage.Included;
    public bool Finished { get; set; } = stage.Finished;

    internal OverallStage ToSetting() => stage with { Included = Included, Finished = Finished };
}
