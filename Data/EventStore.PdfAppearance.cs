namespace PunchDesk.Data;

internal sealed record PdfAppearance(byte[]? LeftLogo = null, byte[]? RightLogo = null,
    string ChiefJudge = "", string Secretary = "");

public sealed partial class EventStore
{
    internal PdfAppearance GetPdfAppearance(long eventId)
    {
        using var connection = Open();
        using var command = Command(connection, """
            SELECT left_logo, right_logo, chief_judge, secretary
            FROM pdf_appearance WHERE competition_id = $event
            """, ("$event", eventId));
        using var row = command.ExecuteReader();
        return row.Read()
            ? new PdfAppearance(row[0] as byte[], row[1] as byte[], row.GetString(2), row.GetString(3))
            : new PdfAppearance();
    }

    internal void SavePdfAppearance(long eventId, PdfAppearance appearance)
    {
        using var connection = Open();
        using var command = Command(connection, """
            INSERT INTO pdf_appearance (competition_id, left_logo, right_logo, chief_judge, secretary)
            SELECT id, $left, $right, $judge, $secretary FROM competitions
            WHERE id = $event AND is_trashed = 0
            ON CONFLICT(competition_id) DO UPDATE SET
                logo_revision = logo_revision + CASE
                    WHEN left_logo IS excluded.left_logo AND right_logo IS excluded.right_logo THEN 0 ELSE 1 END,
                left_logo = excluded.left_logo, right_logo = excluded.right_logo,
                chief_judge = excluded.chief_judge, secretary = excluded.secretary
            """, ("$event", eventId), ("$left", appearance.LeftLogo), ("$right", appearance.RightLogo),
            ("$judge", appearance.ChiefJudge.Trim()), ("$secretary", appearance.Secretary.Trim()));
        if (command.ExecuteNonQuery() != 1)
            throw new RegistrationException("Змагання вже недоступне.");
        NotifyResultsChanged(eventId);
    }

    internal (long Revision, bool Left, bool Right) GetPdfLogoInfo(long eventId)
    {
        using var connection = Open();
        using var command = Command(connection, """
            SELECT logo_revision, left_logo IS NOT NULL, right_logo IS NOT NULL
            FROM pdf_appearance WHERE competition_id = $event
            """, ("$event", eventId));
        using var row = command.ExecuteReader();
        return row.Read() ? (row.GetInt64(0), row.GetBoolean(1), row.GetBoolean(2)) : default;
    }

    internal byte[]? GetPdfLogo(long eventId, bool right)
    {
        using var connection = Open();
        using var command = Command(connection, """
            SELECT CASE WHEN $right THEN a.right_logo ELSE a.left_logo END
            FROM pdf_appearance a JOIN competitions c ON c.id = a.competition_id
            WHERE c.id = $event AND c.is_trashed = 0
            """, ("$event", eventId), ("$right", right));
        return command.ExecuteScalar() as byte[];
    }
}
