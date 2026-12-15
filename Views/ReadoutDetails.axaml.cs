using System.Globalization;
using Avalonia.Controls;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class ReadoutDetails : UserControl
{
    public ReadoutDetails()
    {
        InitializeComponent();
        ShowEmpty("Зчитування чипа", "Виберіть зчитування");
    }

    internal void ShowEmpty(string heading, string status)
    {
        ReadoutHeading.Text = heading;
        ReadoutCaption.IsVisible = false;
        SetStatus(status, isIssue: false);
        Timing.IsVisible = Comparison.IsVisible = NoPunches.IsVisible = ReadoutIssues.IsVisible = false;
        ComparisonRows.ItemsSource = null;
    }

    internal void ShowReadout(CardReadout readout, IReadOnlyList<CardPunch> punches, Course? course)
    {
        var rows = CourseCheck.Compare(course, punches);
        var issues = new List<string>();
        if (readout.Start is null)
            issues.Add("Немає старту");
        if (readout.Finish is null)
            issues.Add("Немає фінішу");

        var elapsed = readout.Finish - readout.Start;
        if (elapsed < TimeSpan.Zero)
            issues.Add("Фініш раніше за старт");

        var missing = rows.Where(row => row.Match == PunchMatch.Missing).Select(row => row.ExpectedCode).ToArray();
        var outOfOrder = rows.Where(row => row.Match == PunchMatch.OutOfOrder && row.ExpectedCode.HasValue)
            .Select(row => row.ExpectedCode).ToArray();
        if (missing.Length > 0)
            issues.Add($"Пропущено КП {string.Join(", ", missing)}");
        if (outOfOrder.Length > 0)
            issues.Add($"Поза порядком КП {string.Join(", ", outOfOrder)}");

        var status = (readout.ParticipantId, course, elapsed) switch
        {
            (null, _, _) => "Чип не прив’язано",
            (_, null, _) => "Дистанцію не призначено",
            (_, _, null) => "Неповна зчитка",
            _ when elapsed < TimeSpan.Zero => "Перевірте час старту й фінішу",
            _ when missing.Length > 0 || outOfOrder.Length > 0 => "Помилки на дистанції",
            _ => "Дистанцію пройдено"
        };
        SetStatus(status, isIssue: issues.Count > 0 || course is null);
        ReadoutHeading.Text = readout.ParticipantName ?? $"Чип {readout.Chip}";
        var receivedAt = readout.ReceivedAt.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss", CultureInfo.InvariantCulture);
        ReadoutCaption.Text = readout.ParticipantId.HasValue ? $"Чип {readout.Chip} · {receivedAt}" : receivedAt;
        if (readout.SimulationRunId.HasValue)
            ReadoutCaption.Text += " · Тестове";
        if (course is not null)
            ReadoutCaption.Text += $"\n{readout.ClassName} · {course.Name}";
        ReadoutCaption.IsVisible = true;
        StartTime.Text = FormatTime(readout.Start);
        FinishTime.Text = FormatTime(readout.Finish);
        ToolTip.SetTip(StartTime, readout.Start?.ToString("dd.MM.yyyy HH:mm:ss zzz", CultureInfo.InvariantCulture));
        ToolTip.SetTip(FinishTime, readout.Finish?.ToString("dd.MM.yyyy HH:mm:ss zzz", CultureInfo.InvariantCulture));
        ElapsedTime.Text = elapsed is { Ticks: >= 0 } duration
            ? $"{(long)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}" : "—";
        Timing.IsVisible = true;
        ReadoutIssues.Text = string.Join(" · ", issues);
        ToolTip.SetTip(ReadoutIssues, ReadoutIssues.Text);
        ReadoutIssues.IsVisible = issues.Count > 0;
        CourseColumn.IsVisible = course is not null;
        ComparisonRows.ItemsSource = rows.Select(row => new PunchComparisonRow(row)).ToArray();
        Comparison.IsVisible = rows.Count > 0;
        NoPunches.IsVisible = rows.Count == 0;
    }

    private void SetStatus(string status, bool isIssue)
    {
        OverallStatus.Text = status;
        OverallStatus.Classes.Set("error", isIssue);
    }

    internal static string FormatTime(DateTimeOffset? time) => time?.ToString("HH:mm:ss", CultureInfo.InvariantCulture) ?? "—";
}

internal sealed record PunchComparisonRow(PunchComparison Comparison)
{
    public string Expected => Comparison.ExpectedCode?.ToString(CultureInfo.InvariantCulture) ?? "—";
    public string Recorded => Comparison.Punch is { } punch ? $"{punch.Code} · {ReadoutDetails.FormatTime(punch.Time)}" : "—";
    public string Status => Comparison.Match switch
    {
        PunchMatch.Matched => "Взято",
        PunchMatch.Missing => "Пропущено",
        PunchMatch.Extra => "Зайва відмітка",
        PunchMatch.OutOfOrder => "Поза порядком",
        _ => ""
    };
    public bool IsIssue => Comparison.Match is PunchMatch.Missing or PunchMatch.OutOfOrder;
}
