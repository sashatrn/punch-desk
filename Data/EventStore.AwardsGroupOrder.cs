using System.Text.Json;

namespace PunchDesk.Data;

internal sealed record AwardsGroupOrder(IReadOnlyList<string> Groups, IReadOnlyList<string> ClubCategories)
{
    internal static AwardsGroupOrder Default { get; } = new([], []);
}

public sealed partial class EventStore
{
    internal AwardsGroupOrder GetAwardsGroupOrder(long eventId)
    {
        using var connection = Open();
        using var command = Command(connection, """
            SELECT group_order FROM awards_settings WHERE competition_id = $event
            """, ("$event", eventId));
        return command.ExecuteScalar() is string json
            ? JsonSerializer.Deserialize<AwardsGroupOrder>(json) ?? AwardsGroupOrder.Default
            : AwardsGroupOrder.Default;
    }

    internal void SaveAwardsGroupOrder(long eventId, AwardsGroupOrder order)
    {
        using var connection = Open();
        using var command = Command(connection, """
            INSERT INTO awards_settings(competition_id, group_order)
            SELECT id, $order FROM competitions WHERE id = $event AND is_trashed = 0
            ON CONFLICT(competition_id) DO UPDATE SET group_order = excluded.group_order
            """, ("$event", eventId), ("$order", JsonSerializer.Serialize(order)));
        if (command.ExecuteNonQuery() != 1)
            throw new RegistrationException("Змагання вже недоступне.");
    }
}
