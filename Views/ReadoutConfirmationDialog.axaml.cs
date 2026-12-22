using Avalonia.Controls;
using Avalonia.Automation;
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

    internal ReadoutConfirmationDialog(string title, string prompt, string action, string destinationLabel, IReadOnlyList<string> choices)
        : this(title, prompt, action)
    {
        Destination.ItemsSource = choices;
        Destination.PlaceholderText = destinationLabel;
        AutomationProperties.SetName(Destination, destinationLabel);
        Destination.IsVisible = true;
        ConfirmButton.IsEnabled = false;
    }

    internal int DestinationIndex => Destination.SelectedIndex;

    private void DestinationChanged(object? sender, SelectionChangedEventArgs e) =>
        ConfirmButton.IsEnabled = Destination.SelectedIndex >= 0;

    private void Confirm(object? sender, RoutedEventArgs e) => Close(true);

    private void Cancel(object? sender, RoutedEventArgs e) => Close(false);
}
