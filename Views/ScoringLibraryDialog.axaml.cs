using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

internal sealed record ScoringLibraryRow(ScoringLibraryEntry Entry)
{
    public string Name => Entry.Rule.Name;
    public string Type => Entry.Rule.Type == ScoringRuleType.Team ? "Командне" : "Індивідуальне";
    public string Source => Entry.BuiltIn ? "Вбудоване" : "Власне";
    public int Revision => Entry.Revision;
}

public partial class ScoringLibraryDialog : Window
{
    private static readonly FilePickerFileType TomlFile = new("Правило TOML") { Patterns = ["*.toml"] };
    private readonly EventStore _store;
    private readonly long _eventId;
    private readonly AppliedScoringRules _selection;

    internal ScoringLibraryDialog(EventStore store, long eventId, AppliedScoringRules selection)
    {
        _store = store;
        _eventId = eventId;
        _selection = selection;
        InitializeComponent();
        Load();
    }

    private ScoringLibraryEntry? Selected => (Rules.SelectedItem as ScoringLibraryRow)?.Entry;

    private void Load(string? selected = null)
    {
        selected ??= Selected?.Rule.Id;
        var rows = _store.GetScoringLibrary().Select(entry => new ScoringLibraryRow(entry)).ToArray();
        Rules.ItemsSource = rows;
        Rules.SelectedItem = rows.FirstOrDefault(row => row.Entry.Rule.Id == selected) ?? rows.FirstOrDefault();
        RefreshButtons();
    }

    private void SelectedRuleChanged(object? sender, SelectionChangedEventArgs e) => RefreshButtons();

    private void RefreshButtons() =>
        OpenRule.IsEnabled = CopyRule.IsEnabled = CopyToml.IsEnabled = ExportRule.IsEnabled = Selected is not null;

    private async void NewIndividual(object? sender, RoutedEventArgs e) => await Run(() =>
        Edit(ScoringToml.Copy(BuiltInScoringRules.Individual(ResultScoring.ThousandPoints)!, "Нові індивідуальні бали")));
    private async void NewTeam(object? sender, RoutedEventArgs e) => await Run(() =>
        Edit($"""
            schema_version = 1
            id = "rule-{Guid.NewGuid():N}"
            name = "Чотири найкращі від клубу"
            type = "team"
            take = 4
            """));

    private async void Open(object? sender, RoutedEventArgs e) => await Run(OpenSelected);
    private async void OpenSelectedRow(object? sender, TappedEventArgs e)
    {
        if (e.Source is Avalonia.Visual visual && visual.FindAncestorOfType<DataGridRow>() is not null)
            await Run(OpenSelected);
    }

    private Task OpenSelected() => Selected is { } entry ? Edit(entry.Rule.Source, entry, codeFirst: entry.BuiltIn) : Task.CompletedTask;

    private async void Copy(object? sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (Selected is { } entry)
            await Edit(ScoringToml.Copy(entry.Rule, $"{entry.Rule.Name} · копія"));
    });

    private async void CopyText(object? sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (Selected is { } entry && Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(entry.Rule.Source);
            Feedback.Text = "Код правила скопійовано.";
        }
    });

    private async void Paste(object? sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (Clipboard is { } clipboard)
            await ImportDraft(await clipboard.TryGetTextAsync() ?? "");
    });

    private async void Import(object? sender, RoutedEventArgs e) => await Run(async () =>
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            { Title = "Імпортувати правило", FileTypeFilter = [TomlFile] });
        if (files.FirstOrDefault() is not { } file)
            return;
        using (file)
        await using (var stream = await file.OpenReadAsync())
        using (var reader = new StreamReader(stream, new UTF8Encoding(false, true)))
        {
            var buffer = new char[ScoringToml.MaximumLength + 1];
            var length = await reader.ReadBlockAsync(buffer);
            await ImportDraft(new string(buffer, 0, length));
        }
    });

    private Task ImportDraft(string source)
    {
        var parsed = ScoringToml.Parse(source);
        if (_store.GetScoringLibrary().Any(entry => entry.Rule.Id == parsed.Id))
            source = ScoringToml.Copy(parsed, $"{parsed.Name} · копія");
        return Edit(source, codeFirst: true);
    }

    private async void Export(object? sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (Selected is not { } entry)
            return;
        using var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Експортувати правило TOML", SuggestedFileName = entry.Rule.Id + ".toml",
            DefaultExtension = "toml", FileTypeChoices = [TomlFile], ShowOverwritePrompt = true
        });
        if (file is null)
            return;
        await using var output = await file.OpenWriteAsync();
        if (output.CanSeek)
            output.SetLength(0);
        await using var writer = new StreamWriter(output);
        await writer.WriteAsync(entry.Rule.Source);
    });

    private async Task Edit(string source, ScoringLibraryEntry? entry = null, bool codeFirst = false)
    {
        var saved = await new ScoringRuleEditor(_store, _eventId, _selection, source, entry, codeFirst)
            .ShowDialog<ScoringLibraryEntry?>(this);
        if (saved is not null)
            Load(saved.Rule.Id);
    }

    private async Task Run(Func<Task> action)
    {
        Feedback.Text = null;
        Feedback.Classes.Set("error", false);
        try { await action(); }
        catch (Exception error) when (error is RegistrationException or SqliteException or IOException
            or UnauthorizedAccessException or DecoderFallbackException or InvalidOperationException)
        {
            Feedback.Text = error.Message;
            Feedback.Classes.Set("error", true);
        }
    }

    private void CloseLibrary(object? sender, RoutedEventArgs e) => Close();
}
