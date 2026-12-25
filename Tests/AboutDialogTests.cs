using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;
using PunchDesk.Views;
using Xunit;

namespace PunchDesk.Tests;

public sealed class AboutDialogTests
{
    [AvaloniaFact]
    public async Task AboutUsesTheAppIconAndVersionWithoutAnOpenCompetition()
    {
        var directory = Directory.CreateTempSubdirectory("punchdesk-about-test-");
        var window = new MainWindow(new EventStore(Path.Combine(directory.FullName, "event.db")));
        window.Show();
        try
        {
            var nativeMenu = NativeMenu.GetMenu(Application.Current!)!;
            Assert.Equal("Про Відмітку…", Assert.IsType<NativeMenuItem>(nativeMenu.Items[0]).Header);

            var about = window.FindControl<MenuItem>("AboutMenu")!;
            Assert.Equal("Про Відмітку…", about.Header);
            about.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

            var dialog = Assert.Single(window.OwnedWindows.OfType<AboutDialog>());
            about.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Same(dialog, Assert.Single(window.OwnedWindows.OfType<AboutDialog>()));
            Assert.Equal("Відмітка", dialog.FindControl<TextBlock>("AppTitle")!.Text);
            Assert.NotNull(dialog.FindControl<Image>("AppLogo")!.Source);
            var version = typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
                .InformationalVersion.Split('+', 2)[0];
            Assert.Equal($"Версія {version}", dialog.FindControl<TextBlock>("AppVersion")!.Text);

            dialog.FindControl<Button>("CloseButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.UIThread.InvokeAsync(() => { });
            Assert.Empty(window.OwnedWindows);
        }
        finally
        {
            window.Close();
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }
}
