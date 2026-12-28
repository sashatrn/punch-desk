using PunchDesk.Data;

namespace PunchDesk.Reports;

internal sealed record StageResultsReport(string Title, string Date, bool Simulated, bool ShowPoints,
    IReadOnlyList<StageResultsReport.Group> Groups)
{
    internal sealed record Group(string Name, IReadOnlyList<Row> Rows)
    {
        public int? TimeLimitMinutes { get; init; }
        public string? TimeLimit => TimeLimitMinutes is int limit ? CourseTimeLimit.FormatHours(limit) : null;
    }

    internal sealed record Row(int? Place, string Name, string Club, int? Points, string? Time, string? Behind, string Status)
    {
        internal long ResultId { get; init; }
        internal string? TeamName { get; init; }
        public long? Collected { get; init; }
        public long? Penalty { get; init; }
        public long? Net { get; init; }
        public IReadOnlyList<string>? Members { get; init; }
        public IReadOnlyList<RelayLeg>? Legs { get; init; }
        public string? Progress { get; init; }
    }

    internal sealed record RelayLeg(int Number, string? Name, string? FamilyName, string? Course, string? Time, string? Total,
        string Status, bool IsIssue);

    public IReadOnlyList<ResultsTab> Navigation { get; init; } = [];
    public ResultsLogos? Logos { get; init; }
    public bool ShowTeamResults { get; init; }
    public IReadOnlyList<TeamResultGroup> TeamGroups { get; init; } = [];
    internal IReadOnlyList<string> TeamCategoryNames { get; init; } = [];
    public string? RogaineRules { get; init; }
    public string? ScoringError { get; init; }
    public bool IsTeamRogaine { get; init; }
    public bool IsRelay { get; init; }

    internal static StageResultsReport? Load(EventStore store, long eventId) =>
        store.GetResults(eventId) is { } individual ? From(individual) :
        store.GetTeamRogaineSnapshot(eventId) is { } teams ? From(teams) :
        store.GetRelaySnapshot(eventId) is { } relay ? From(relay) : null;

    internal static StageResultsReport From(RelaySnapshot snapshot) => new StageResultsReport(
        snapshot.Competition.DisplayName, snapshot.Competition.DisplayDate, snapshot.Simulated, false,
        snapshot.Teams.GroupBy(result => result.Team.GroupId)
            .OrderBy(group => group.First().Team.Group, StringComparer.CurrentCultureIgnoreCase)
            .Select(group => new Group(group.First().Team.Group, RankRelayGroup(group))).ToArray()) { IsRelay = true };

    private static Row[] RankRelayGroup(IEnumerable<RelayResult> results)
    {
        var place = 0;
        long? previous = null;
        return results.Select(result => (Result: result, Seconds: result.Elapsed is { } time ? IndividualResults.RoundSeconds(time) : (long?)null))
            .OrderBy(entry => entry.Seconds is null).ThenBy(entry => entry.Seconds)
            .ThenByDescending(entry => entry.Result.ReadCount).ThenBy(entry => entry.Result.Team.Number)
            .Select((entry, index) =>
            {
                var result = entry.Result;
                if (entry.Seconds is not null && entry.Seconds != previous)
                    place = index + 1;
                previous = entry.Seconds;
                return new Row(entry.Seconds is null ? null : place, $"№ {result.Team.Number} · {result.Team.Name}", "", null,
                    FormatDuration(result.Elapsed), null, result.Status)
                {
                    ResultId = result.Team.Id,
                    TeamName = result.Team.Name,
                    Progress = $"{result.ReadCount}/{result.Legs.Count} зчиток",
                    Legs = result.Legs.Select(leg => new RelayLeg(leg.Number, leg.Member?.Name, leg.Member?.FamilyName, leg.Course?.Name,
                        FormatDuration(leg.Elapsed), FormatDuration(leg.Total), leg.Status, leg.IsIssue)).ToArray()
                };
            }).ToArray();
    }

    public static StageResultsReport From(ResultSnapshot snapshot) => new StageResultsReport(
        snapshot.Competition.DisplayName,
        snapshot.Competition.DisplayDate,
        snapshot.HasSimulatedResults,
        snapshot.Competition.Rogaine is null && (snapshot.Competition.Rules is { } individualRules
            ? individualRules.Individual is not null : snapshot.Competition.Scoring != ResultScoring.None),
        snapshot.Groups.Select(group => new Group(group.Name, group.Rows.Select(FormatRow).ToArray())
        {
            TimeLimitMinutes = group.TimeLimitMinutes
        }).ToArray())
    {
        ShowTeamResults = snapshot.Competition.Rogaine is null && snapshot.ScoringError is null &&
            (snapshot.Competition.Rules is { } selected ? selected.Team is not null : snapshot.Competition.TeamScoring != TeamScoring.None),
        TeamGroups = snapshot.Competition.Rogaine is null ? TeamResults.Build(snapshot) : [],
        TeamCategoryNames = snapshot.Competition.Rogaine is null ? TeamResults.CategoryNames(snapshot.Competition) : [],
        ScoringError = snapshot.ScoringError,
        RogaineRules = snapshot.Competition.Rogaine is { } rules ? FormatRogaineRules(rules) : null
    };

    internal static StageResultsReport From(TeamRogaineSnapshot snapshot) => new StageResultsReport(
        snapshot.Competition.DisplayName,
        snapshot.Competition.DisplayDate,
        snapshot.Teams.Any(team => team.Members.Any(member => member.Readout?.Simulated == true)),
        false,
        snapshot.Teams.GroupBy(team => team.Team.ClassId)
            .OrderBy(group => group.First().Team.ClassName, StringComparer.CurrentCultureIgnoreCase)
            .Select(group => new Group(group.First().Team.ClassName,
                TeamRogaineResults.RankGroup(group).Select(row => FormatTeamRow(row.Result, row.Place)).ToArray())
            {
                TimeLimitMinutes = group.First().TimeLimitMinutes
            }).ToArray())
    {
        IsTeamRogaine = true,
        RogaineRules = FormatRogaineRules(snapshot.Competition.Rogaine!, isTeam: true)
    };

    private static string FormatRogaineRules(RogaineRules rules, bool isTeam = false)
    {
        var format = isTeam ? "Командний рогейн" : "Рогейн";
        var description = $"{format} · Ліміт {CourseTimeLimit.FormatHours(rules.LimitMinutes)} год за замовчуванням · Штраф {rules.PenaltyPerMinute} за кожну розпочату хвилину понад ліміт";
        if (rules.MaxOvertimeMinutes is int maximum)
            description += $" · Допустиме перевищення {maximum} хв";
        if (isTeam && rules.MaxTeamControlIntervalMinutes is int interval)
            description += $" · Інтервал на КП до {interval} хв";
        return description;
    }

    private static Row FormatRow(IndividualResult result) => new(result.Place, result.Name, result.Club, result.Points,
        FormatDuration(result.Elapsed),
        result.Behind > TimeSpan.Zero ? $"+{FormatDuration(result.Behind)}" : null,
        result.Rogaine?.Overdue > TimeSpan.Zero ? "Понад ліміт" : StatusLabel(result.Status))
    {
        ResultId = result.ParticipantId,
        Collected = result.Rogaine?.Collected,
        Penalty = result.Rogaine?.Penalty,
        Net = result.Rogaine?.Net
    };

    private static Row FormatTeamRow(TeamRogaineResult result, int? place) => new(
        place, $"№ {result.Team.Number} · {result.Team.Name}", "", null, FormatDuration(result.Elapsed), null, TeamStatusLabel(result))
    {
        ResultId = result.Team.Id,
        TeamName = result.Team.Name,
        Members = result.Team.Members.Select(member => member.Name).ToArray(),
        Collected = result.Score?.Collected ?? (result.Status == TeamRogaineStatus.OverTime ? result.CollectedPoints : null),
        Penalty = result.Score?.Penalty,
        Net = result.Score?.Net
    };

    internal static string TeamStatusLabel(TeamRogaineResult result) => result.Status switch
    {
        TeamRogaineStatus.WaitingForReadouts => "Очікує на зчитки",
        TeamRogaineStatus.MissingStart => "Спільний старт не задано",
        TeamRogaineStatus.MissingFinish => "Бракує фінішу",
        TeamRogaineStatus.InvalidTime => "Некоректний час фінішу",
        TeamRogaineStatus.NoCourse => "Дистанцію не призначено",
        TeamRogaineStatus.OverTime => StatusLabel(ReadoutStatus.Disqualified),
        TeamRogaineStatus.Ok => "OK",
        _ => "Потребує перевірки"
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
