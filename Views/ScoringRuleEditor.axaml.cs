using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class ScoringRuleEditor : Window
{
    private readonly EventStore _store;
    private readonly long _eventId;
    private readonly AppliedScoringRules _selection;
    private readonly ScoringLibraryEntry? _entry;
    private string? _fieldSource;
    private (string Name, string? Formula, string? Places, string? Otherwise, string? Take) _fields;
    private bool _switching;

    internal ScoringRuleEditor(EventStore store, long eventId, AppliedScoringRules selection, string source,
        ScoringLibraryEntry? entry = null, bool codeFirst = false)
    {
        _store = store;
        _eventId = eventId;
        _selection = selection;
        _entry = entry;
        _switching = true;
        InitializeComponent();
        Heading.Text = entry?.Rule.Name ?? "Нове правило";
        Code.Text = source;
        Code.IsReadOnly = entry?.BuiltIn == true;
        SaveRule.IsVisible = !Code.IsReadOnly;
        RuleName.IsReadOnly = Formula.IsReadOnly = Places.IsReadOnly = Otherwise.IsReadOnly = Take.IsReadOnly = Code.IsReadOnly;
        EditorTabs.SelectedIndex = codeFirst ? 1 : 0;
        _switching = false;
        if (!codeFirst)
            LoadFields();
    }

    private void TabChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_switching || !ReferenceEquals(e.Source, EditorTabs))
            return;
        if (EditorTabs.SelectedIndex == 0)
            Run(LoadFields);
        else if (_fieldSource is not null)
            Run(UpdateCode, onErrorTab: 0);
    }

    private void LoadFields()
    {
        _fieldSource = null;
        var source = Code.Text ?? "";
        var rule = ScoringToml.Parse(source);
        var fields = ScoringToml.Form(source);
        RuleName.Text = fields.Name;
        Formula.Text = fields.Formula;
        Places.Text = fields.Places;
        Otherwise.Text = fields.Otherwise;
        Take.Text = fields.Take;
        FormulaFields.IsVisible = fields.Formula is not null;
        PlaceFields.IsVisible = fields.Places is not null;
        TeamFields.IsVisible = rule.Type == ScoringRuleType.Team;
        _fields = fields;
        _fieldSource = source;
        Report(null);
    }

    private void UpdateCode()
    {
        if (_fieldSource is not { } source || Code.IsReadOnly)
            return;
        var name = RuleName.Text ?? "";
        var formula = FormulaFields.IsVisible ? Formula.Text ?? "" : null;
        var places = PlaceFields.IsVisible ? Places.Text ?? "" : null;
        var otherwise = PlaceFields.IsVisible ? Otherwise.Text : null;
        var take = TeamFields.IsVisible ? Take.Text : null;
        if ((name, formula, places, otherwise, take) != _fields)
        {
            var updated = ScoringToml.EditForm(source, name, formula, places, otherwise, take);
            ScoringToml.Parse(updated);
            Code.Text = updated;
            _fieldSource = updated;
            _fields = (name, formula, places, otherwise, take);
        }
        if (EditorTabs.SelectedIndex != 0)
            _fieldSource = null;
    }

    private ScoringRule Draft()
    {
        if (EditorTabs.SelectedIndex == 0)
            UpdateCode();
        return ScoringToml.Parse(Code.Text ?? "");
    }

    private void Check(object? sender, RoutedEventArgs e) => Run(() =>
    {
        var rule = Draft();
        Report($"Правило «{rule.Name}» пройшло перевірку.");
    }, onErrorTab: EditorTabs.SelectedIndex);

    private async void Preview(object? sender, RoutedEventArgs e)
    {
        try
        {
            var draft = Draft();
            var rules = draft.Type == ScoringRuleType.Individual
                ? _selection with { Individual = draft } : _selection with { Team = draft };
            await new ScoringPreviewDialog(_store, _eventId, rules).ShowDialog(this);
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            Report(error.Message, isError: true);
        }
    }

    private void Save(object? sender, RoutedEventArgs e) => Run(() =>
    {
        if (Code.IsReadOnly)
            return;
        var draft = Draft();
        Close(_store.SaveScoringRule(draft.Source, _entry));
    }, onErrorTab: EditorTabs.SelectedIndex);

    private void Cancel(object? sender, RoutedEventArgs e) => Close();

    private void Run(Action action, int onErrorTab = 1)
    {
        try { action(); }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            _switching = true;
            EditorTabs.SelectedIndex = onErrorTab;
            _switching = false;
            Report(error.Message, isError: true);
        }
    }

    private void Report(string? text, bool isError = false)
    {
        Feedback.Text = text;
        Feedback.Classes.Set("error", isError);
        Feedback.IsVisible = text is not null;
    }
}
