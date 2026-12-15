using Avalonia.Controls;
using Avalonia.Interactivity;

namespace PunchDesk.Views;

public partial class ReadoutRollbackDialog : Window
{
    public ReadoutRollbackDialog() => InitializeComponent();

    private void Confirm(object? sender, RoutedEventArgs e) => Close(true);

    private void Cancel(object? sender, RoutedEventArgs e) => Close(false);
}
