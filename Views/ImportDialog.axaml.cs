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
    private readonly ComboBox[] _mapping;
    private List<ParticipantRow> _rows = [];
    private int[]? _previewMapping;
    private bool _previewHasHeader;
    private bool _settingColumns;

    internal ImportDialog(EventStore store, long eventId, ClipboardTable table)
    {
        _store = store;
        _eventId = eventId;
        _table = table;
        InitializeComponent();
        GridColumnLayout.Attach(this, Preview, store, "excel-preview");
        _mapping = [FamilySource, GivenSource, ClassSource, ClubSource, ChipSource];
        HasHeader.IsChecked = table.HasHeader;
        HasHeader.IsCheckedChanged += (_, _) => LoadColumns();
        foreach (var selector in _mapping)
            selector.SelectionChanged += (_, _) => RebuildPreview();
        LoadColumns();
    }

    private void LoadColumns()
    {
        _settingColumns = true;
        var header = HasHeader.IsChecked == true;
        var options = new[] { "Пропустити" }.Concat(Enumerable.Range(0, _table.Width)
            .Select(index => _table.ColumnLabel(index, header))).ToArray();
        for (var field = 0; field < _mapping.Length; field++)
        {
            _mapping[field].ItemsSource = options;
            _mapping[field].SelectedIndex = _table.DefaultColumn(field, header) + 1;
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
                current.IsChipRented = old.IsChipRented;
            }
        }

        _rows = rows;
        _previewMapping = mapping;
        _previewHasHeader = hasHeader;
        Preview.ItemsSource = _rows;
        ValidatePreview();
    }

    private int[] GetMapping() => _mapping.Select(selector => selector.SelectedIndex - 1).ToArray();

    private void PreviewEdited(object? sender, DataGridCellEditEndedEventArgs e)
    {
        if (e.EditAction == DataGridEditAction.Commit)
            ValidatePreview();
    }

    private void ValidatePreview()
    {
        try
        {
            _store.ValidateParticipants(_eventId, _rows);
            var mapping = GetMapping();
            var duplicated = mapping.Where(index => index >= 0).GroupBy(index => index).Any(group => group.Count() > 1);
            var errorCount = _rows.Count(row => row.Error.Length > 0);
            Summary.Text = $"Рядків: {_rows.Count} · З помилками: {errorCount}";
            Error.Text = duplicated ? "Один стовпець можна призначити лише одному полю." : "";
            ImportButton.IsEnabled = _rows.Count > 0 && errorCount == 0 && !duplicated;
        }
        catch (SqliteException error)
        {
            Error.Text = error.Message;
            ImportButton.IsEnabled = false;
        }
    }

    private void Import(object? sender, RoutedEventArgs e)
    {
        if (!Preview.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true))
            return;

        ValidatePreview();
        if (!ImportButton.IsEnabled)
            return;

        try
        {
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
