using System.Diagnostics;
using System.Text.Json;
using Avalonia.Controls;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

internal static class GridColumnLayout
{
    public static void Attach(Window window, DataGrid grid, EventStore store, string gridKey)
    {
        const DataGridStateSections sections = DataGridStateSections.Columns;
        var options = new DataGridStateOptions
        {
            ColumnKeySelector = column => column.ColumnKey,
            ColumnKeyResolver = key => grid.Columns.FirstOrDefault(column => Equals(column.ColumnKey, key))
        };

        try
        {
            if (store.GetGridLayout(gridKey) is { } saved)
                DataGridStatePersistence.RestoreStateFromString(grid, saved, sections, options);
        }
        catch (Exception error) when (error is SqliteException or JsonException or DataGridStatePersistenceException)
        {
            Trace.TraceWarning("Could not restore the column layout for {0}: {1}", gridKey, error.Message);
        }

        var initialLayout = DataGridStatePersistence.SerializeStateToString(grid, sections, options);
        window.Closed += (_, _) =>
        {
            try
            {
                var layout = DataGridStatePersistence.SerializeStateToString(grid, sections, options);
                if (layout != initialLayout)
                    store.SaveGridLayout(gridKey, layout);
            }
            catch (Exception error) when (error is SqliteException or DataGridStatePersistenceException)
            {
                Trace.TraceWarning("Could not save the column layout for {0}: {1}", gridKey, error.Message);
            }
        };
    }
}
