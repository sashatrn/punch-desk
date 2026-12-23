using Avalonia.Controls;
using Avalonia.Interactivity;
using PunchDesk.Data;

namespace PunchDesk.Views;

internal sealed record ResultScoringSelection(ResultScoring Individual, TeamScoring Team);

public partial class ResultScoringDialog : Window
{
    private static readonly (ResultScoring Value, string Label, string Description)[] IndividualOptions =
    [
        (ResultScoring.None, "Без балів", "Місця у групі визначаються за часом проходження дистанції."),
        (ResultScoring.ThousandPoints, "1000 балів лідеру", "1000 × час лідера групи / час учасника, з округленням до цілого. Бали отримують учасники зі статусом OK."),
        (ResultScoring.SideBySide, "Пліч-о-пліч", "Перші чотири місця дають 100, 95, 90 і 85 балів. Далі на бал менше за кожне місце, мінімум 1. Незарахований результат дає 0 балів."),
        (ResultScoring.Military, "Військовий", "Перші п’ять місць дають 45, 42, 40, 38 і 36 балів. Далі на бал менше за кожне місце, мінімум 1. Незарахований результат дає 0 балів.")
    ];

    private static readonly (TeamScoring Value, string Label, string Description)[] TeamOptions =
    [
        (TeamScoring.None, "Вимкнено", "Таблиця результатів містить лише індивідуальний залік."),
        (TeamScoring.SideBySide, "Пліч-о-пліч", "За шкалою «Пліч-о-пліч» команді зараховуються до 6 найкращих результатів у 5–9 класах і до 4 у 9–12 класах. За рівності балів порівнюються перші, другі й наступні місця. За повної рівності місце спільне. Категорію групи можна задати вручну або визначити за її назвою, наприклад «Ж5–6» чи «Ч11–12»."),
        (TeamScoring.Military, "Військовий", "Складаються бали за військовою шкалою за всі зараховані результати команди. За рівності балів команди впорядковуються за назвою. У групі можна вибрати категорію вручну. Автоматичний розподіл використовує ВВНЗ і ЗСУ в назвах груп, решта груп входять до загального заліку.")
    ];

    public ResultScoringDialog() : this(ResultScoring.None, TeamScoring.None)
    {
    }

    internal ResultScoringDialog(ResultScoring scoring, TeamScoring teamScoring)
    {
        InitializeComponent();
        Scoring.ItemsSource = IndividualOptions.Select(option => option.Label).ToArray();
        TeamMethod.ItemsSource = TeamOptions.Select(option => option.Label).ToArray();
        Scoring.SelectedIndex = Array.FindIndex(IndividualOptions, option => option.Value == scoring);
        TeamMethod.SelectedIndex = Array.FindIndex(TeamOptions, option => option.Value == teamScoring);
        Scoring.SelectionChanged += (_, _) => UpdateDescriptions();
        TeamMethod.SelectionChanged += (_, _) => UpdateDescriptions();
        UpdateDescriptions();
    }

    private void UpdateDescriptions()
    {
        ScoringDescription.Text = Scoring.SelectedIndex >= 0 ? IndividualOptions[Scoring.SelectedIndex].Description : null;
        TeamDescription.Text = TeamMethod.SelectedIndex >= 0 ? TeamOptions[TeamMethod.SelectedIndex].Description : null;
        SaveScoring.IsEnabled = Scoring.SelectedIndex >= 0 && TeamMethod.SelectedIndex >= 0;
    }

    private void Save(object? sender, RoutedEventArgs e)
    {
        if (Scoring.SelectedIndex >= 0 && TeamMethod.SelectedIndex >= 0)
            Close(new ResultScoringSelection(IndividualOptions[Scoring.SelectedIndex].Value, TeamOptions[TeamMethod.SelectedIndex].Value));
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close();
}
