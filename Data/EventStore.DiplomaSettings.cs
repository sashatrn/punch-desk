using System.Text.Json;
using PunchDesk.Reports;

namespace PunchDesk.Data;

internal sealed record DiplomaSettings(DiplomaLayout Layout, byte[]? Background = null, string? BackgroundName = null);

public sealed partial class EventStore
{
    internal DiplomaSettings GetDiplomaSettings(long eventId)
    {
        using var connection = Open();
        using var command = Command(connection, """
            SELECT layout, background, background_name FROM diploma_settings WHERE competition_id = $event
            """, ("$event", eventId));
        using var row = command.ExecuteReader();
        if (!row.Read())
            return new DiplomaSettings(DiplomaLayout.Default);

        var layout = JsonSerializer.Deserialize<DiplomaLayout>(row.GetString(0))
            ?? throw new RegistrationException("Не вдалося прочитати збережений макет дипломів.");
        return new DiplomaSettings(layout, row[1] as byte[], row[2] as string);
    }

    internal void SaveDiplomaSettings(long eventId, DiplomaSettings settings)
    {
        using var connection = Open();
        using var command = Command(connection, """
            INSERT INTO diploma_settings (competition_id, layout, background, background_name)
            SELECT id, $layout, $background, $name FROM competitions WHERE id = $event AND is_trashed = 0
            ON CONFLICT(competition_id) DO UPDATE SET
                layout = excluded.layout, background = excluded.background, background_name = excluded.background_name
            """, ("$event", eventId), ("$layout", JsonSerializer.Serialize(settings.Layout)),
            ("$background", settings.Background), ("$name", settings.BackgroundName));
        if (command.ExecuteNonQuery() != 1)
            throw new RegistrationException("Змагання вже недоступне.");
    }
}
