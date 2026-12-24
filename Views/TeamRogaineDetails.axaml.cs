using System.Globalization;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Media;
using PunchDesk.Data;
using PunchDesk.Reports;

namespace PunchDesk.Views;

public partial class TeamRogaineDetails : UserControl
{
    private IReadOnlyList<RogaineTeamMember> _columns = [];

    public TeamRogaineDetails()
    {
        InitializeComponent();
        TeamControlMatrix.FrozenColumnCount = 2;
    }

    internal void ShowResult(TeamRogaineResult? result)
    {
        TeamHeading.Text = result is null ? "Команда недоступна" : $"№ {result.Team.Number} · {result.Team.Name}";
        TeamCaption.IsVisible = TeamProgress.IsVisible = TeamStatus.IsVisible = TeamTiming.IsVisible = TeamControlMatrix.IsVisible = result is not null;
        TeamScore.IsVisible = result?.Score is not null || result?.Status == TeamRogaineStatus.OverTime;
        if (result is null)
        {
            TeamControlMatrix.ItemsSource = Array.Empty<TeamMatrixRow>();
            return;
        }

        TeamCaption.Text = $"{result.Team.ClassName} · {result.Team.CourseName}";
        TeamProgress.Text = $"Зчитано {result.ReadoutCount} із {result.Members.Count}";
        TeamStatus.Text = result.Status switch
        {
            TeamRogaineStatus.WaitingForReadouts => "Очікує на зчитки",
            TeamRogaineStatus.MissingStart => "Спільний старт не задано",
            TeamRogaineStatus.MissingFinish => "Бракує фінішу",
            TeamRogaineStatus.InvalidTime => "Некоректний час фінішу",
            TeamRogaineStatus.NoCourse => "Дистанцію не призначено",
            TeamRogaineStatus.OverTime => IndividualResultsReport.StatusLabel(ReadoutStatus.Disqualified),
            _ => result.Score?.Overdue > TimeSpan.Zero ? "Понад ліміт" : "OK"
        };
        TeamStatus.Classes.Set("error", result.Status is TeamRogaineStatus.InvalidTime or TeamRogaineStatus.OverTime);
        TeamTiming.Text = $"Старт {ReadoutDetails.FormatTime(result.Start)} · Фініш {ReadoutDetails.FormatTime(result.Finish)} · Час {IndividualResultsReport.FormatDuration(result.Elapsed) ?? "—"}";
        TeamScore.Text = result.Score is { } score
            ? $"Бали за КП · {score.Collected}   Штраф · {score.Penalty}   Підсумок · {score.Net}"
            : $"Бали за КП · {result.CollectedPoints}";

        var members = result.Members.Select(member => member.Member).ToArray();
        if (!_columns.SequenceEqual(members))
        {
            while (TeamControlMatrix.Columns.Count > 2)
                TeamControlMatrix.Columns.RemoveAt(TeamControlMatrix.Columns.Count - 1);
            for (var index = 0; index < members.Length; index++)
            {
                var header = new TextBlock { Text = members[index].Name, TextTrimming = TextTrimming.CharacterEllipsis };
                ToolTip.SetTip(header, members[index].Name);
                TeamControlMatrix.Columns.Add(new DataGridTextColumn { Header = header, Width = new(120), Binding = new Binding($"Members[{index}]") });
            }
            _columns = members;
        }

        TeamMatrixRow[] rows =
        [
            new("Фініш", "", result.Members.Select(member => member.Readout switch
            {
                null => "Чекаємо",
                { Finish: null } => "Немає фінішу",
                { Finish: var time } => ReadoutDetails.FormatTime(time)
            }).ToArray()),
            ..result.Controls.Select(control => new TeamMatrixRow(CourseControl.FormatCode(control.Code),
                control.Status switch
                {
                    TeamControlStatus.Counted => control.Points.ToString(CultureInfo.InvariantCulture),
                    TeamControlStatus.IntervalExceeded => "Перевищено інтервал",
                    TeamControlStatus.MissingTime => "Бракує часу відмітки",
                    _ => "—"
                },
                result.Members.Select(member => FormatControl(member, control.Code)).ToArray()))
        ];
        TeamControlMatrix.ItemsSource = rows;
    }

    private static string FormatControl(TeamMemberResult member, int code)
    {
        if (member.Readout is null)
            return "…";
        if (!member.Controls.Contains(code))
            return "—";

        var punches = member.Controls[code];
        var times = punches.Select(punch => punch.Time).OfType<DateTimeOffset>().ToArray();
        if (times.Length == 0)
            return "✓";

        var first = times.Min();
        var last = times.Max();
        var display = ReadoutDetails.FormatTime(first);
        if (first != last)
            display += $"\n{ReadoutDetails.FormatTime(last)}";
        return times.Length == punches.Count() ? display : $"{display} · ?";
    }
}

internal sealed record TeamMatrixRow(string Control, string Credit, IReadOnlyList<string> Members);
