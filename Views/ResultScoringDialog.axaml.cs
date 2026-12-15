using Avalonia.Controls;
using Avalonia.Interactivity;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class ResultScoringDialog : Window
{
    public ResultScoringDialog()
    {
        InitializeComponent();
        Scoring.SelectedIndex = 0;
    }

    internal ResultScoringDialog(ResultScoring scoring) : this()
    {
        Scoring.SelectedIndex = scoring == ResultScoring.ThousandPoints ? 1 : 0;
    }

    private void Save(object? sender, RoutedEventArgs e) =>
        Close(Scoring.SelectedIndex == 1 ? ResultScoring.ThousandPoints : ResultScoring.None);

    private void Cancel(object? sender, RoutedEventArgs e) => Close();
}
