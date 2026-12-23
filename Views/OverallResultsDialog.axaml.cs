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

    public OverallResultsDialog() : this(new OverallResultsSettings(ResultScoring.None, []))
    {
    }

    internal OverallResultsDialog(OverallResultsSettings settings)
    {
        InitializeComponent();
        _stages = settings.Stages.Select(stage => new OverallStageChoice(stage)).ToArray();
        StageChoices.ItemsSource = _stages;
        Method.ItemsSource = Methods.Select(OverallResultsReport.MethodLabel).ToArray();
        Method.SelectionChanged += (_, _) => UpdateDescription();
        Method.SelectedIndex = Array.IndexOf(Methods, settings.Scoring);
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
            Close(new OverallResultsSettings(Methods[Method.SelectedIndex], _stages.Select(stage => stage.ToSetting()).ToArray()));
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
