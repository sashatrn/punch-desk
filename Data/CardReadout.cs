namespace PunchDesk.Data;

public sealed record CardPunch(int Code, DateTimeOffset? Time);

public sealed record CardReadoutInput(int Chip, DateTimeOffset ReceivedAt, DateTimeOffset? Start,
    DateTimeOffset? Finish, IReadOnlyList<CardPunch> Punches);

public sealed record CardReadout(long Id, int Chip, DateTimeOffset ReceivedAt, DateTimeOffset? Start,
    DateTimeOffset? Finish, long? ParticipantId, string? ParticipantName, string? ClassName, long? CourseId, int PunchCount)
{
    public Guid? SimulationRunId { get; init; }
    public bool IsChipRented { get; init; }
    public bool IsDeleted { get; init; }
}
