namespace PunchDesk.Data;

internal sealed record ReaderPreferences(string? PortName = null, bool RentalPromptEnabled = true, int RentalPromptVolume = 100);

public sealed partial class EventStore
{
    internal ReaderPreferences GetReaderPreferences() => Read("""
        SELECT port_name, rental_prompt_enabled, rental_prompt_volume FROM reader_preferences WHERE id = 1
        """, row => new ReaderPreferences(row.IsDBNull(0) ? null : row.GetString(0), row.GetBoolean(1), row.GetInt32(2)))
        .SingleOrDefault() ?? new ReaderPreferences();

    internal void SaveReaderPreferences(ReaderPreferences preferences)
    {
        using var connection = Open();
        using var command = Command(connection, """
            INSERT INTO reader_preferences(id, port_name, rental_prompt_enabled, rental_prompt_volume)
            VALUES (1, $port, $enabled, $volume)
            ON CONFLICT(id) DO UPDATE SET port_name = excluded.port_name, rental_prompt_enabled = excluded.rental_prompt_enabled,
                rental_prompt_volume = excluded.rental_prompt_volume
            """, ("$port", preferences.PortName), ("$enabled", preferences.RentalPromptEnabled),
            ("$volume", preferences.RentalPromptVolume));
        command.ExecuteNonQuery();
    }
}
