namespace PunchDesk.Data;

public sealed partial class EventStore
{
    internal string? GetReceiptPrinter()
    {
        using var connection = Open();
        using var command = Command(connection, "SELECT printer_name FROM print_preferences WHERE id = 1");
        return command.ExecuteScalar() as string;
    }

    internal void SaveReceiptPrinter(string printerName)
    {
        using var connection = Open();
        using var command = Command(connection, """
            INSERT INTO print_preferences(id, printer_name) VALUES (1, $printer)
            ON CONFLICT(id) DO UPDATE SET printer_name = excluded.printer_name
            """, ("$printer", printerName));
        command.ExecuteNonQuery();
    }
}
