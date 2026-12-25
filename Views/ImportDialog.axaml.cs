using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class ImportDialog : Window
{
    private readonly EventStore _store;
    private readonly long _eventId;
    private readonly ClipboardTable _table;
    private readonly bool _isTeamRogaine;
    private readonly bool _isRelay;
    private bool HasTeams => _isTeamRogaine || _isRelay;
    private IReadOnlyList<RelayImportEntry?>? _relayPreview;
    private readonly (int Field, ComboBox Selector)[] _mapping;
    private RogaineTeamImportPreview? _teamPreview;
    private List<ParticipantRow> _rows = [];
    private int[]? _previewMapping;
    private bool _previewHasHeader;
    private bool _settingColumns;

    internal ImportDialog(EventStore store, Competition competition, ClipboardTable table)
    {
        _store = store;
        _eventId = competition.Id;
        _table = table;
        _isTeamRogaine = competition.IsTeamRogaine;
        _isRelay = competition.IsRelay;
        InitializeComponent();
        var clubColumn = Preview.Columns.Single(column => Equals(column.ColumnKey, "club"));
        TeamSourcePanel.IsVisible = HasTeams;
        TeamNumberSourcePanel.IsVisible = HasTeams;
        StartNumberSourcePanel.IsVisible = !HasTeams;
        RelayLegSourcePanel.IsVisible = _isRelay;
        if (!_isRelay)
        {
            MappingPanel.ColumnDefinitions.RemoveAt(8);
            Preview.Columns.Remove(Preview.Columns.Single(column => Equals(column.ColumnKey, "relay-leg")));
        }
        if (HasTeams)
        {
            Width = 1180;
            clubColumn.Header = ClubLabel.Text = "Клуб";
            Preview.Columns.Remove(Preview.Columns.Single(column => Equals(column.ColumnKey, "start-number")));
        }
        else
        {
            MappingPanel.ColumnDefinitions.RemoveAt(ClipboardTable.TeamNumberField);
            Preview.Columns.Remove(Preview.Columns.Single(column => Equals(column.ColumnKey, "team")));
            Preview.Columns.Remove(Preview.Columns.Single(column => Equals(column.ColumnKey, "team-number")));
        }

        GridColumnLayout.Attach(this, Preview, store, _isRelay ? "excel-relay-preview" : HasTeams ? "excel-team-preview" : "excel-preview");
        _mapping = [(0, FamilySource), (1, GivenSource), (2, ClassSource), (3, ClubSource), (4, ChipSource),
            (ClipboardTable.RentalField, RentalSource),
            ..HasTeams
                ? new[] { (ClipboardTable.TeamField, TeamSource), (ClipboardTable.TeamNumberField, TeamNumberSource) }
                : new[] { (ClipboardTable.StartNumberField, StartNumberSource) },
            .._isRelay ? new[] { (ClipboardTable.RelayLegField, RelayLegSource) } : Array.Empty<(int, ComboBox)>()];
        HasHeader.IsChecked = table.HasHeaders(HasTeams, _isRelay);
        HasHeader.IsCheckedChanged += (_, _) => LoadColumns();
        foreach (var (_, selector) in _mapping)
            selector.SelectionChanged += (_, _) => RebuildPreview();
        LoadColumns();
    }

    private void LoadColumns()
    {
        _settingColumns = true;
        var header = HasHeader.IsChecked == true;
        var options = new[] { "Пропустити" }.Concat(Enumerable.Range(0, _table.Width)
            .Select(index => _table.ColumnLabel(index, header))).ToArray();
        foreach (var (field, selector) in _mapping)
        {
            selector.ItemsSource = options;
            selector.SelectedIndex = _table.DefaultColumn(field, header, HasTeams, _isRelay) + 1;
        }

        _settingColumns = false;
        RebuildPreview();
    }

    private void RebuildPreview()
    {
        if (_settingColumns)
            return;

        var mapping = GetMapping();
        var hasHeader = HasHeader.IsChecked == true;
        var rows = _table.CreateRows(mapping, hasHeader);
        if (_previewMapping is { } previousMapping)
        {
            var rowOffset = (hasHeader ? 1 : 0) - (_previewHasHeader ? 1 : 0);
            var first = Math.Max(0, -rowOffset);
            var end = Math.Min(rows.Count, _rows.Count - rowOffset);
            for (var index = first; index < end; index++)
            {
                var old = _rows[index + rowOffset];
                var current = rows[index];
                if (mapping[0] == previousMapping[0])
                    current.FamilyName = old.FamilyName;
                if (mapping[1] == previousMapping[1])
                    current.GivenName = old.GivenName;
                if (mapping[2] == previousMapping[2])
                    current.ClassName = old.ClassName;
                if (mapping[3] == previousMapping[3])
                    current.Club = old.Club;
                if (mapping[4] == previousMapping[4])
                    current.Chip = old.Chip;
                if (!HasTeams && mapping[ClipboardTable.StartNumberField] == previousMapping[ClipboardTable.StartNumberField])
                    current.StartNumber = old.StartNumber;
                if (HasTeams && mapping[ClipboardTable.TeamField] == previousMapping[ClipboardTable.TeamField])
                    current.ImportTeamName = old.ImportTeamName;
                if (HasTeams && mapping[ClipboardTable.TeamNumberField] == previousMapping[ClipboardTable.TeamNumberField])
                    current.ImportTeamNumber = old.ImportTeamNumber;
                if (_isRelay && mapping[ClipboardTable.RelayLegField] == previousMapping[ClipboardTable.RelayLegField])
                    current.ImportRelayLeg = old.ImportRelayLeg;
                if (mapping[ClipboardTable.RentalField] == previousMapping[ClipboardTable.RentalField])
                {
                    current.IsChipRented = old.IsChipRented;
                    current.InvalidRentalValue = old.InvalidRentalValue;
                }
            }
        }

        _rows = rows;
        _previewMapping = mapping;
        _previewHasHeader = hasHeader;
        Preview.ItemsSource = _rows;
        ValidatePreview();
    }

    private int[] GetMapping()
    {
        var mapping = new int[ClipboardTable.FieldCount];
        Array.Fill(mapping, -1);
        foreach (var (field, selector) in _mapping)
            mapping[field] = selector.SelectedIndex - 1;
        return mapping;
    }

    private void PreviewEdited(object? sender, DataGridCellEditEndedEventArgs e)
    {
        if (e.EditAction == DataGridEditAction.Commit)
            ValidatePreview();
    }

    private void PreviewRentalChanged(object? sender, RoutedEventArgs e) => ValidatePreview();

    private void ValidatePreview()
    {
        _teamPreview = null;
        _relayPreview = null;
        try
        {
            if (_isTeamRogaine)
                _teamPreview = _store.PreviewRogaineTeamImport(_eventId, _rows);
            else if (_isRelay)
                _relayPreview = _store.PreviewRelayImport(_eventId, _rows);
            else
                _store.ValidateParticipants(_eventId, _rows);
            var mapping = GetMapping();
            var duplicated = mapping.Where(index => index >= 0).GroupBy(index => index).Any(group => group.Count() > 1);
            var errorCount = _rows.Count(row => row.Error.Length > 0);
            Summary.Text = $"Рядків: {_rows.Count} · З помилками: {errorCount}";
            if (_teamPreview is { } teams)
            {
                var targets = teams.Targets.OfType<RogaineTeamImportTarget>().Distinct().ToArray();
                Summary.Text += $" · Нові команди: {targets.Count(target => target.TeamId is null)}"
                    + $" · Наявні команди: {targets.Count(target => target.TeamId is not null)} · Без команди: {teams.WithoutTeam}";
            }
            Error.Text = duplicated ? "Один стовпець можна призначити лише одному полю." : "";
            ImportButton.IsEnabled = _rows.Count > 0 && errorCount == 0 && !duplicated;
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            Error.Text = error.Message;
            ImportButton.IsEnabled = false;
        }
    }

    private void Import(object? sender, RoutedEventArgs e)
    {
        if (!Preview.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true))
            return;

        if (!HasTeams)
            ValidatePreview();
        if (!ImportButton.IsEnabled)
            return;

        try
        {
            if (_teamPreview is { } teams)
                _store.ImportRogaineTeamParticipants(_eventId, _rows, teams);
            else if (_relayPreview is { } relay)
                _store.ImportRelayParticipants(_eventId, _rows, relay);
            else
                _store.AddParticipants(_eventId, _rows);
            Close(true);
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            ValidatePreview();
            Error.Text = error.Message;
        }
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close(false);
}
