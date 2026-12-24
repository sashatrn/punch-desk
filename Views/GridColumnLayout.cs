using System.Diagnostics;
using System.Text.Json;
using Avalonia.Controls;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

internal static class GridColumnLayout
{
    private const DataGridStateSections Sections = DataGridStateSections.Columns;

    public static void Attach(Window window, DataGrid grid, EventStore store, string gridKey)
    {
        var initialLayout = Restore(grid, store, gridKey);
        window.Closed += (_, _) => Save(grid, store, gridKey, initialLayout);
    }

    internal static string Restore(DataGrid grid, EventStore store, string gridKey)
    {
        try
        {
            if (store.GetGridLayout(gridKey) is { } saved)
                DataGridStatePersistence.RestoreStateFromString(grid, saved, Sections, OptionsFor(grid));
        }
        catch (Exception error) when (error is SqliteException or JsonException or DataGridStatePersistenceException)
        {
            Trace.TraceWarning("Could not restore the column layout for {0}: {1}", gridKey, error.Message);
        }

        return DataGridStatePersistence.SerializeStateToString(grid, Sections, OptionsFor(grid));
    }

    internal static void Save(DataGrid grid, EventStore store, string gridKey, string initialLayout)
    {
        try
        {
            var layout = DataGridStatePersistence.SerializeStateToString(grid, Sections, OptionsFor(grid));
            if (layout != initialLayout)
                store.SaveGridLayout(gridKey, layout);
        }
        catch (Exception error) when (error is SqliteException or JsonException or DataGridStatePersistenceException)
        {
            Trace.TraceWarning("Could not save the column layout for {0}: {1}", gridKey, error.Message);
        }
    }

    private static DataGridStateOptions OptionsFor(DataGrid grid) => new()
    {
        ColumnKeySelector = column => column.ColumnKey,
        ColumnKeyResolver = key => grid.Columns.FirstOrDefault(column => Equals(column.ColumnKey, key))
    };
}
