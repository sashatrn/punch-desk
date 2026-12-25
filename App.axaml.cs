using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;
using PunchDesk.Views;

namespace PunchDesk;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    private async void ShowAbout(object? sender, EventArgs e)
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow { IsVisible: true } window })
            await window.ShowAboutAsync();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            try
            {
                var directory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PunchDesk");
                var path = Environment.GetEnvironmentVariable("PUNCHDESK_DATABASE")
                    ?? Path.Combine(directory, "punchdesk.db");
                desktop.MainWindow = new MainWindow(new EventStore(path));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException)
            {
                desktop.MainWindow = new Window
                {
                    Title = "Відмітка",
                    Width = 560,
                    SizeToContent = SizeToContent.Height,
                    Content = new TextBlock
                    {
                        Margin = new Thickness(24),
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                        Text = $"Не вдалося відкрити базу змагань.\n{error.Message}"
                    }
                };
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
