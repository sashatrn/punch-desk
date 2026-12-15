using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class CompetitionPickerDialog : Window
{
    public CompetitionPickerDialog(IReadOnlyList<Competition> competitions, long? current)
    {
        InitializeComponent();
        CompetitionPicker.ItemsSource = competitions;
        CompetitionPicker.SelectedItem = competitions.FirstOrDefault(item => item.Id == current)
            ?? competitions.FirstOrDefault();
        Opened += (_, _) => CompetitionPicker.Focus();
    }

    private void Open(object? sender, RoutedEventArgs e)
    {
        if (e is TappedEventArgs && e.Source is Control source
            && source.FindAncestorOfType<ListBoxItem>(includeSelf: true) is null)
            return;

        if (CompetitionPicker.SelectedItem is Competition competition)
            Close(competition);
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close();
}
