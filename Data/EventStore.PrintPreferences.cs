using Microsoft.Data.Sqlite;
using PunchDesk.Reports;

namespace PunchDesk.Data;

internal sealed record ReceiptPrintPreferences(string? PrinterName = null, bool AutoPrint = false, bool IncludeStandings = true,
    bool QueueUsb = true);

public sealed partial class EventStore
{
    private static void InitializePrintPreferences(SqliteConnection connection, SqliteTransaction transaction)
    {
        const string columns = """
            id INTEGER PRIMARY KEY CHECK(id = 1), printer_name TEXT,
            auto_print INTEGER NOT NULL DEFAULT 0 CHECK(auto_print IN (0, 1)),
            include_standings INTEGER NOT NULL DEFAULT 1 CHECK(include_standings IN (0, 1)),
            queue_usb INTEGER NOT NULL DEFAULT 1 CHECK(queue_usb IN (0, 1))
            """;
        Execute($"CREATE TABLE IF NOT EXISTS print_preferences ({columns})");
        Execute($"""
            CREATE TABLE IF NOT EXISTS receipt_usb_profiles (
                printer_uri TEXT PRIMARY KEY NOT NULL,
                width_dots INTEGER NOT NULL CHECK(width_dots BETWEEN {UsbReceiptProfile.MinWidth} AND {UsbReceiptProfile.MaxWidth}),
                cut INTEGER NOT NULL CHECK(cut IN (0, 1, 2))
            );
            """);

        var requiredPrinter = false;
        var existing = new HashSet<string>(StringComparer.Ordinal);
        using (var query = Command(connection, """SELECT name, "notnull" FROM pragma_table_info('print_preferences')"""))
        {
            query.Transaction = transaction;
            using var rows = query.ExecuteReader();
            while (rows.Read())
            {
                var name = rows.GetString(0);
                existing.Add(name);
                requiredPrinter |= name == "printer_name" && rows.GetBoolean(1);
            }
        }

        if (requiredPrinter)
        {
            var autoPrint = existing.Contains("auto_print") ? "auto_print" : "0";
            var standings = existing.Contains("include_standings") ? "include_standings" : "1";
            var queueUsb = existing.Contains("queue_usb") ? "queue_usb" : "1";
            Execute($"""
                CREATE TABLE print_preferences_new ({columns});
                INSERT INTO print_preferences_new SELECT id, printer_name, {autoPrint}, {standings}, {queueUsb} FROM print_preferences;
                DROP TABLE print_preferences;
                ALTER TABLE print_preferences_new RENAME TO print_preferences;
                """);
            return;
        }

        if (!existing.Contains("auto_print"))
            Execute("ALTER TABLE print_preferences ADD COLUMN auto_print INTEGER NOT NULL DEFAULT 0 CHECK(auto_print IN (0, 1))");
        if (!existing.Contains("include_standings"))
            Execute("ALTER TABLE print_preferences ADD COLUMN include_standings INTEGER NOT NULL DEFAULT 1 CHECK(include_standings IN (0, 1))");
        if (!existing.Contains("queue_usb"))
            Execute("ALTER TABLE print_preferences ADD COLUMN queue_usb INTEGER NOT NULL DEFAULT 1 CHECK(queue_usb IN (0, 1))");

        void Execute(string sql)
        {
            using var command = Command(connection, sql);
            command.Transaction = transaction;
            command.ExecuteNonQuery();
        }
    }

    internal ReceiptPrintPreferences GetReceiptPrintPreferences() => Read("""
        SELECT printer_name, auto_print, include_standings, queue_usb FROM print_preferences WHERE id = 1
        """, row => new ReceiptPrintPreferences(row.IsDBNull(0) ? null : row.GetString(0), row.GetBoolean(1), row.GetBoolean(2), row.GetBoolean(3)))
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
        using var command = Command(connection, "UPDATE print_preferences SET auto_print = $enabled WHERE id = 1 AND printer_name IS NOT NULL",
            ("$enabled", enabled));
        if (command.ExecuteNonQuery() != 1)
            throw new RegistrationException("Спочатку виберіть принтер для сплітів.");
    }

    internal void SetReceiptStandings(bool enabled)
    {
        using var connection = Open();
        using var command = Command(connection, """
            INSERT INTO print_preferences(id, include_standings) VALUES (1, $enabled)
            ON CONFLICT(id) DO UPDATE SET include_standings = excluded.include_standings
            """, ("$enabled", enabled));
        command.ExecuteNonQuery();
    }

    internal void SetReceiptUsbQueue(bool enabled)
    {
        using var connection = Open();
        using var command = Command(connection, """
            INSERT INTO print_preferences(id, queue_usb) VALUES (1, $enabled)
            ON CONFLICT(id) DO UPDATE SET queue_usb = excluded.queue_usb
            """, ("$enabled", enabled));
        command.ExecuteNonQuery();
    }

    internal UsbReceiptProfile GetReceiptUsbProfile(string printer) => Read("""
        SELECT width_dots, cut FROM receipt_usb_profiles WHERE printer_uri = $printer
        """, row => new UsbReceiptProfile(row.GetInt32(0), (UsbReceiptCut)row.GetInt32(1)), ("$printer", printer))
        .SingleOrDefault() ?? CupsReceiptPrinter.DefaultUsbProfile(printer);

    internal void SaveReceiptUsbProfile(string printer, UsbReceiptProfile profile)
    {
        if (!CupsReceiptPrinter.IsUsb(printer) || !profile.IsValid)
            throw new RegistrationException("Перевірте ширину друку та режим обрізання USB-принтера.");

        using var connection = Open();
        using var command = Command(connection, """
            INSERT INTO receipt_usb_profiles(printer_uri, width_dots, cut) VALUES ($printer, $width, $cut)
            ON CONFLICT(printer_uri) DO UPDATE SET width_dots = excluded.width_dots, cut = excluded.cut
            """, ("$printer", printer), ("$width", profile.WidthDots), ("$cut", (int)profile.Cut));
        command.ExecuteNonQuery();
    }
}
