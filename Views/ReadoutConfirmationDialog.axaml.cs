using Avalonia.Controls;
using Avalonia.Interactivity;

namespace PunchDesk.Views;

public partial class ReadoutConfirmationDialog : Window
{
    public ReadoutConfirmationDialog(string title, string prompt, string action)
    {
        InitializeComponent();
        Title = title;
        Prompt.Text = prompt;
        ConfirmButton.Content = action;
    }

    private void Confirm(object? sender, RoutedEventArgs e) => Close(true);

    private void Cancel(object? sender, RoutedEventArgs e) => Close(false);
}
