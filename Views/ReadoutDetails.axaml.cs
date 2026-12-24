using System.Globalization;
using Avalonia.Controls;
using PunchDesk.Data;
using PunchDesk.Reports;

namespace PunchDesk.Views;

public partial class ReadoutDetails : UserControl
{
    public ReadoutDetails()
    {
        InitializeComponent();
        ShowEmpty("Зчитування чипа", "Виберіть зчитування");
    }

    internal void RememberColumnLayout(Window owner, EventStore store, string key) =>
        GridColumnLayout.Attach(owner, ComparisonRows, store, key);

    internal void ShowEmpty(string heading, string status)
    {
        ReadoutHeading.Text = heading;
        ReadoutCaption.IsVisible = false;
        RentedChipBadge.IsVisible = false;
        SetStatus(status, isIssue: false);
        Timing.IsVisible = ComparisonRows.IsVisible = NoPunches.IsVisible = ReadoutIssues.IsVisible = false;
        ScoreSummary.IsVisible = false;
        ComparisonRows.ItemsSource = null;
    }

    internal void ShowReadout(CardReadout readout, IReadOnlyList<CardPunch> punches, Course? course,
        RogaineRules? rules = null, IReadOnlyDictionary<int, int>? pointsByCode = null, bool teamMode = false)
    {
        var freeOrder = rules is not null && !teamMode;
        var comparisonCourse = teamMode ? null : course;
        var assessment = ReadoutAssessment.Evaluate(readout.ParticipantId.HasValue, comparisonCourse,
            readout.Start, readout.Finish, punches, teamMode ? null : rules);
        var rows = assessment.Comparison;
        var issues = new List<string>();
        if (readout.Start is null && !teamMode)
            issues.Add("Немає старту");
        if (readout.Finish is null)
            issues.Add("Немає фінішу");

        var elapsed = assessment.Elapsed;
        var score = assessment.Status == ReadoutStatus.Ok ? assessment.Rogaine?.Score(elapsed!.Value, rows, pointsByCode) : null;
        if (elapsed < TimeSpan.Zero)
            issues.Add("Фініш раніше за старт");
        else if (elapsed == TimeSpan.Zero)
            issues.Add("Старт і фініш мають однаковий час");

        var missing = rows.Where(row => row.Match == PunchMatch.Missing).Select(row => row.ExpectedName).ToArray();
        var outOfOrder = rows.Where(row => row.Match == PunchMatch.OutOfOrder).Select(row => row.ExpectedName).OfType<string>().ToArray();
        if (missing.Length > 0)
            issues.Add($"Пропущено КП {string.Join(", ", missing)}");
        if (outOfOrder.Length > 0)
            issues.Add($"Поза порядком КП {string.Join(", ", outOfOrder)}");
        if (assessment.Status == ReadoutStatus.Disqualified && assessment.Rogaine is { } effectiveRules)
            issues.Add($"Ліміт {CourseTimeLimit.FormatHours(effectiveRules.LimitMinutes)} год · Допустиме перевищення {effectiveRules.MaxOvertimeMinutes} хв");
        else if (assessment.Status == ReadoutStatus.Disqualified && course?.TimeLimitMinutes is int limit)
            issues.Add($"Ліміт дистанції {CourseTimeLimit.FormatHours(limit)} год");

        var status = assessment.Status switch
        {
            ReadoutStatus.Unlinked => "Чип не прив’язано",
            _ when teamMode => "Чип зчитано",
            ReadoutStatus.NoCourse => "Дистанцію не призначено",
            ReadoutStatus.Incomplete => "Неповна зчитка",
            ReadoutStatus.InvalidTime => "Перевірте час старту й фінішу",
            ReadoutStatus.CourseError => "Помилки на дистанції",
            ReadoutStatus.Disqualified => StageResultsReport.StatusLabel(assessment.Status),
            _ when score?.Overdue > TimeSpan.Zero => "Понад ліміт",
            _ => "Дистанцію пройдено"
        };
        SetStatus(status, isIssue: issues.Count > 0 || !teamMode && course is null);
        ReadoutHeading.Text = readout.ParticipantName ?? $"Чип {readout.Chip}";
        var receivedAt = readout.ReceivedAt.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss", CultureInfo.InvariantCulture);
        ReadoutCaption.Text = readout.ParticipantId.HasValue ? $"Чип {readout.Chip} · {receivedAt}" : receivedAt;
        if (readout.SimulationRunId.HasValue)
            ReadoutCaption.Text += " · Тестове";
        if (course is not null)
            ReadoutCaption.Text += $"\n{readout.ClassName} · {course.Name}";
        ReadoutCaption.IsVisible = true;
        RentedChipBadge.IsVisible = readout.IsChipRented;
        StartTime.Text = FormatTime(readout.Start);
        FinishTime.Text = FormatTime(readout.Finish);
        ToolTip.SetTip(StartTime, readout.Start?.ToString("dd.MM.yyyy HH:mm:ss zzz", CultureInfo.InvariantCulture));
        ToolTip.SetTip(FinishTime, readout.Finish?.ToString("dd.MM.yyyy HH:mm:ss zzz", CultureInfo.InvariantCulture));
        ElapsedTime.Text = freeOrder ? StageResultsReport.FormatDuration(elapsed) ?? "—"
            : elapsed is { Ticks: >= 0 } duration
            ? $"{(long)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}" : "—";
        Timing.IsVisible = true;
        ScoreSummary.IsVisible = score is not null;
        if (score is not null)
        {
            ScoreSummary.Text = $"Бали за КП: {score.Collected} · Штраф: {score.Penalty} · Підсумок: {score.Net}";
            if (score.Overdue > TimeSpan.Zero)
            {
                var overdue = score.Overdue < TimeSpan.FromSeconds(1)
                    ? "менше 1 с" : StageResultsReport.FormatDuration(score.Overdue);
                ScoreSummary.Text += $"\nПонад ліміт: {overdue}";
            }
        }
        ReadoutIssues.Text = string.Join(" · ", issues);
        ToolTip.SetTip(ReadoutIssues, ReadoutIssues.Text);
        ReadoutIssues.IsVisible = issues.Count > 0;
        var courseColumn = ComparisonRows.Columns[0];
        courseColumn.IsVisible = freeOrder || comparisonCourse is not null;
        courseColumn.Header = freeOrder ? "КП" : "Дистанція";
        ComparisonRows.Columns[1].Header = freeOrder ? "Час" : "На чипі";
        ComparisonRows.Columns[2].Header = freeOrder ? "Бали" : "Звірка";
        ComparisonRows.ItemsSource = rows.Select(row => new PunchComparisonRow(row, freeOrder,
            freeOrder && row.ExpectedCode is int code
                ? pointsByCode?.GetValueOrDefault(code, RogaineRules.DefaultControlPoints) ?? RogaineRules.DefaultControlPoints
                : null)).ToArray();
        ComparisonRows.IsVisible = rows.Count > 0;
        NoPunches.IsVisible = rows.Count == 0;
    }

    private void SetStatus(string status, bool isIssue)
    {
        OverallStatus.Text = status;
        OverallStatus.Classes.Set("error", isIssue);
    }

    internal static string FormatTime(DateTimeOffset? time) => time?.ToString("HH:mm:ss", CultureInfo.InvariantCulture) ?? "—";
}

internal sealed record PunchComparisonRow(PunchComparison Comparison, bool FreeOrder = false, int? Points = null)
{
    public string Expected => FreeOrder ? Comparison.Punch?.Code.ToString(CultureInfo.InvariantCulture) ?? "—"
        : Comparison.ExpectedName ?? "—";
    public string Recorded => Comparison.Punch is not { } punch ? "—" : FreeOrder ? ReadoutDetails.FormatTime(punch.Time)
        : $"{punch.Code} · {ReadoutDetails.FormatTime(punch.Time)}";
    public string Status => FreeOrder ? Points?.ToString(CultureInfo.InvariantCulture) ?? "—" : Comparison.Match switch
    {
        PunchMatch.Matched => "ОК",
        PunchMatch.Missing => "Пропущено",
        PunchMatch.Extra => "Зайва відмітка",
        PunchMatch.OutOfOrder => "Поза порядком",
        _ => ""
    };
    public bool IsIssue => Comparison.Match is PunchMatch.Missing or PunchMatch.OutOfOrder;
}
