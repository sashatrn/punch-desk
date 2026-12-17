using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

internal sealed record ReceiptPrintPreferences(string? PrinterName = null, bool AutoPrint = false);

public sealed partial class EventStore
{
    private static void InitializePrintPreferences(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var column = Command(connection, "SELECT COUNT(*) FROM pragma_table_info('print_preferences') WHERE name = 'auto_print'");
        column.Transaction = transaction;
        if (column.ExecuteScalar() is 0L)
        {
            using var migrate = Command(connection, """
                ALTER TABLE print_preferences ADD COLUMN auto_print INTEGER NOT NULL DEFAULT 0 CHECK(auto_print IN (0, 1))
                """);
            migrate.Transaction = transaction;
            migrate.ExecuteNonQuery();
        }
    }

    internal ReceiptPrintPreferences GetReceiptPrintPreferences() => Read("""
        SELECT printer_name, auto_print FROM print_preferences WHERE id = 1
        """, row => new ReceiptPrintPreferences(row.GetString(0), row.GetBoolean(1)))
        .SingleOrDefault() ?? new ReceiptPrintPreferences();

    internal void SaveReceiptPrinter(string printerName)
    {
        using var connection = Open();
        using var command = Command(connection, """
            INSERT INTO print_preferences(id, printer_name) VALUES (1, $printer)
            ON CONFLICT(id) DO UPDATE SET printer_name = excluded.printer_name
            """, ("$printer", printerName));
        command.ExecuteNonQuery();
    }

    internal void SetReceiptAutoPrint(bool enabled)
    {
        using var connection = Open();
        using var command = Command(connection, "UPDATE print_preferences SET auto_print = $enabled WHERE id = 1",
            ("$enabled", enabled));
        if (command.ExecuteNonQuery() != 1)
            throw new RegistrationException("Спочатку виберіть принтер для сплітів.");
    }
}
