using System.Globalization;
using PunchDesk.Data;

namespace PunchDesk.Reports;

internal sealed record IndividualResultsReport(string Title, string Date, bool Simulated, bool ShowPoints,
    IReadOnlyList<IndividualResultsReport.Group> Groups)
{
    internal sealed record Group(string Name, IReadOnlyList<Row> Rows);

    internal sealed record Row(int? Place, string Name, string Club, int? Points, string? Time, string? Behind, string Status);

    public static IndividualResultsReport From(ResultSnapshot snapshot) => new(
        snapshot.Competition.DisplayName,
        snapshot.Competition.DisplayDate,
        snapshot.HasSimulatedResults,
        snapshot.Competition.Scoring == ResultScoring.ThousandPoints,
        snapshot.Groups.Select(group => new Group(group.Name, group.Rows.Select(FormatRow).ToArray())).ToArray());

    private static Row FormatRow(IndividualResult result) => new(result.Place, result.Name, result.Club, result.Points,
        FormatDuration(result.Elapsed),
        result.Behind > TimeSpan.Zero ? $"+{FormatDuration(result.Behind)}" : null,
        result.Status switch
        {
            ReadoutStatus.Ok => "Зараховано",
            ReadoutStatus.CourseError => "Помилки на дистанції",
            ReadoutStatus.Incomplete => "Неповна зчитка",
            ReadoutStatus.InvalidTime => "Некоректний час",
            _ => "Потребує перевірки"
        });

    private static string? FormatDuration(TimeSpan? value)
    {
        if (value is not { Ticks: > 0 } duration)
            return null;

        var hours = (long)duration.TotalHours;
        var hoursPrefix = hours == 0 ? "" : $"{hours}:";
        var seconds = $"{duration.Minutes:00}:{duration.Seconds:00}";
        var fraction = duration.Ticks % TimeSpan.TicksPerSecond;
        return hoursPrefix + seconds + (fraction == 0
            ? ""
            : "," + fraction.ToString("0000000", CultureInfo.InvariantCulture).TrimEnd('0'));
    }
}
