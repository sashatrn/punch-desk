using System.Reflection;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace PunchDesk.Views;

public partial class AboutDialog : Window
{
    public AboutDialog()
    {
        InitializeComponent();
        var assembly = typeof(App).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+', 2)[0]
            ?? assembly.GetName().Version?.ToString(3);
        AppVersion.Text = $"Версія {version}";
    }

    private void CloseDialog(object? sender, RoutedEventArgs e) => Close();
}
