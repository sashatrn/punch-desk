using PunchDesk.Data;

namespace PunchDesk.Reports;

internal sealed record IndividualResultsReport(string Title, string Date, bool Simulated, bool ShowPoints,
    IReadOnlyList<IndividualResultsReport.Group> Groups)
{
    internal sealed record Group(string Name, IReadOnlyList<Row> Rows)
    {
        public int? TimeLimitMinutes { get; init; }
        public string? TimeLimit => TimeLimitMinutes is int limit ? CourseTimeLimit.FormatHours(limit) : null;
    }

    internal sealed record Row(int? Place, string Name, string Club, int? Points, string? Time, string? Behind, string Status)
    {
        public long? Collected { get; init; }
        public long? Penalty { get; init; }
        public long? Net { get; init; }
    }

    public IReadOnlyList<ResultsTab> Navigation { get; init; } = [];
    public bool ShowTeamResults { get; init; }
    public IReadOnlyList<TeamResultGroup> TeamGroups { get; init; } = [];
    public string? RogaineRules { get; init; }

    public static IndividualResultsReport From(ResultSnapshot snapshot) => new IndividualResultsReport(
        snapshot.Competition.DisplayName,
        snapshot.Competition.DisplayDate,
        snapshot.HasSimulatedResults,
        snapshot.Competition.Rogaine is null && snapshot.Competition.Scoring != ResultScoring.None,
        snapshot.Groups.Select(group => new Group(group.Name, group.Rows.Select(FormatRow).ToArray())
        {
            TimeLimitMinutes = group.TimeLimitMinutes
        }).ToArray())
    {
        ShowTeamResults = snapshot.Competition.Rogaine is null && snapshot.Competition.TeamScoring != TeamScoring.None,
        TeamGroups = snapshot.Competition.Rogaine is null ? TeamResults.Build(snapshot) : [],
        RogaineRules = snapshot.Competition.Rogaine is { } rules ? FormatRogaineRules(rules) : null
    };

    private static string FormatRogaineRules(RogaineRules rules)
    {
        var description = $"Рогейн · Ліміт {CourseTimeLimit.FormatHours(rules.LimitMinutes)} год за замовчуванням · Штраф {rules.PenaltyPerMinute} за кожну розпочату хвилину понад ліміт";
        return rules.MaxOvertimeMinutes is int maximum ? $"{description} · Допустиме перевищення {maximum} хв" : description;
    }

    private static Row FormatRow(IndividualResult result) => new(result.Place, result.Name, result.Club, result.Points,
        FormatDuration(result.Elapsed),
        result.Behind > TimeSpan.Zero ? $"+{FormatDuration(result.Behind)}" : null,
        result.Rogaine?.Overdue > TimeSpan.Zero ? "Понад ліміт" : StatusLabel(result.Status))
    {
        Collected = result.Rogaine?.Collected,
        Penalty = result.Rogaine?.Penalty,
        Net = result.Rogaine?.Net
    };

    internal static string StatusLabel(ReadoutStatus status) => status switch
    {
        ReadoutStatus.Ok => "OK",
        ReadoutStatus.CourseError => "Помилки на дистанції",
        ReadoutStatus.Incomplete => "Неповна зчитка",
        ReadoutStatus.InvalidTime => "Некоректний час",
        ReadoutStatus.Disqualified => "Перевищення часу",
        _ => "Потребує перевірки"
    };

    internal static string? FormatDuration(TimeSpan? value)
    {
        if (value is not { Ticks: > 0 } duration)
            return null;

        return FormatSeconds(IndividualResults.RoundSeconds(duration));
    }

    internal static string FormatSeconds(long totalSeconds)
    {

        var hours = totalSeconds / 3600;
        var minutes = totalSeconds / 60 % 60;
        var seconds = totalSeconds % 60;
        return hours == 0 ? $"{minutes:00}:{seconds:00}" : $"{hours}:{minutes:00}:{seconds:00}";
    }
}
