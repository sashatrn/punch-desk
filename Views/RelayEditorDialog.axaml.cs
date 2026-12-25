using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class RelayEditorDialog : Window
{
    private readonly Func<long> _save;

    internal RelayEditorDialog(string title, Func<long> save)
    {
        _save = save;
        InitializeComponent();
        Title = title;
    }

    internal static ComboBox Picker(string[] items, string label)
    {
        var picker = new ComboBox { ItemsSource = items, PlaceholderText = label, HorizontalAlignment = HorizontalAlignment.Stretch };
        picker.Classes.Add("form-control");
        AutomationProperties.SetName(picker, label);
        return picker;
    }

    internal static TextBox Input(string label, string? placeholder = null)
    {
        var input = new TextBox { PlaceholderText = placeholder ?? label };
        input.Classes.Add("form-control");
        AutomationProperties.SetName(input, label);
        return input;
    }

    internal static StackPanel Field(string label, Control input) => new()
    {
        Spacing = 4,
        Children = { new TextBlock { Text = label }, input }
    };

    private void Save(object? sender, RoutedEventArgs e)
    {
        try
        {
            Close(_save());
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            Error.Text = error.Message;
            Error.IsVisible = true;
        }
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close();
}
