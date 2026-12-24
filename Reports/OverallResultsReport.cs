using System.Globalization;
using PunchDesk.Data;

namespace PunchDesk.Reports;

internal sealed record ResultsTab(string Name, string Url, bool Current);
internal sealed record ResultsLogos(string? Left, string? Right);

internal sealed record OverallResultsReport(string Title, bool Simulated, bool Provisional, string Method,
    string TotalLabel, IReadOnlyList<string> Stages, IReadOnlyList<OverallResultsReport.Group> Groups)
{
    internal sealed record Group(string Name, IReadOnlyList<Row> Rows);
    internal sealed record Row(int? Place, string Name, string Club, IReadOnlyList<Cell> StageResults, string? Total, string Status);
    internal sealed record Cell(string? Value, string? Status);

    public IReadOnlyList<ResultsTab> Navigation { get; init; } = [];
    public ResultsLogos? Logos { get; init; }
    public string? ScoringError { get; init; }

    internal static string MethodLabel(ResultScoring scoring) => scoring switch
    {
        ResultScoring.None => "Сума часу",
        ResultScoring.ThousandPoints => "Сума балів · 1000 балів лідеру",
        ResultScoring.SideBySide => "Сума балів · Пліч-о-пліч",
        ResultScoring.Military => "Сума балів · військова шкала",
        _ => throw new ArgumentOutOfRangeException(nameof(scoring))
    };

    public static OverallResultsReport From(OverallResultsSnapshot snapshot)
    {
        var byTime = snapshot.Scoring == ResultScoring.None && snapshot.Rule is null;
        var provisional = snapshot.Stages.Any(stage => !stage.Finished);
        return new OverallResultsReport(
            snapshot.Competition.DisplayName, snapshot.Simulated, provisional,
            snapshot.Rule is { } rule ? $"Сума балів · {rule.Name}" : MethodLabel(snapshot.Scoring),
            byTime ? "Сума часу" : "Сума балів", snapshot.Stages.Select(stage => stage.Stage.DisplayName).ToArray(),
            snapshot.Groups.Select(group => new Group(group.Name, group.Rows.Select(FormatRow).ToArray())).ToArray())
        {
            ScoringError = snapshot.ScoringError
        };

        Row FormatRow(OverallResult row)
        {
            var cells = row.StageResults.Select((stage, index) => FormatStage(stage, snapshot.Stages[index].Finished, byTime)).ToArray();
            var total = byTime
                ? (row.Total is long seconds ? StageResultsReport.FormatSeconds(seconds) : null)
                : snapshot.ScoringError is null ? FormatPoints(row.Total ?? 0) : null;
            var status = row.Completed == snapshot.Stages.Count ? "OK" : $"{row.Completed} з {snapshot.Stages.Count} етапів OK";
            return new Row(row.Place, row.Name, row.Club, cells, total, status);
        }
    }

    private static Cell FormatStage(OverallStageResult stage, bool finished, bool byTime)
    {
        if (stage.Result is { Status: ReadoutStatus.Ok } result)
            return new Cell(byTime ? StageResultsReport.FormatDuration(result.Elapsed) : FormatPoints(result.Points ?? 0), null);

        var status = stage.Result is { } other ? StageResultsReport.StatusLabel(other.Status)
            : !stage.Entered ? "Не заявлений" : finished ? "Без результату" : "Очікує зчитку";
        return new Cell(byTime ? null : "0", status);
    }

    private static string FormatPoints(long points) => points.ToString(CultureInfo.InvariantCulture);
}
