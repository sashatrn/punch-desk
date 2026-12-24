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
    private readonly DataGridLength[] _defaultWidths;
    private EventStore? _layoutStore;
    private long? _teamId;
    private (string Key, string Initial)? _layout;

    public TeamRogaineDetails()
    {
        InitializeComponent();
        TeamControlMatrix.FrozenColumnCount = 2;
        _defaultWidths = TeamControlMatrix.Columns.Select(column => column.Width).ToArray();
    }

    internal void RememberColumnLayout(Window owner, EventStore store)
    {
        _layoutStore = store;
        owner.Closed += (_, _) => SaveColumnLayout();
    }

    private void SaveColumnLayout()
    {
        if (_layoutStore is { } store && _layout is { } layout)
            GridColumnLayout.Save(TeamControlMatrix, store, layout.Key, layout.Initial);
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
        TeamStatus.Text = StageResultsReport.TeamStatusLabel(result);
        TeamStatus.Classes.Set("error", result.Status is TeamRogaineStatus.InvalidTime or TeamRogaineStatus.OverTime);
        TeamTiming.Text = $"Старт {ReadoutDetails.FormatTime(result.Start)} · Фініш {ReadoutDetails.FormatTime(result.Finish)} · Час {StageResultsReport.FormatDuration(result.Elapsed) ?? "—"}";
        TeamScore.Text = result.Score is { } score
            ? $"Бали за КП · {score.Collected}   Штраф · {score.Penalty}   Підсумок · {score.Net}"
            : $"Бали за КП · {result.CollectedPoints}";

        var members = result.Members.Select(member => member.Member).ToArray();
        if (_teamId != result.Team.Id || !_columns.SequenceEqual(members))
        {
            SaveColumnLayout();
            while (TeamControlMatrix.Columns.Count > _defaultWidths.Length)
                TeamControlMatrix.Columns.RemoveAt(TeamControlMatrix.Columns.Count - 1);
            for (var index = 0; index < _defaultWidths.Length; index++)
            {
                var column = TeamControlMatrix.Columns[index];
                column.DisplayIndex = index;
                column.Width = _defaultWidths[index];
            }
            for (var index = 0; index < members.Length; index++)
            {
                var header = new TextBlock { Text = members[index].Name, TextTrimming = TextTrimming.CharacterEllipsis };
                ToolTip.SetTip(header, members[index].Name);
                TeamControlMatrix.Columns.Add(new DataGridTextColumn
                {
                    ColumnKey = FormattableString.Invariant($"member-{members[index].ParticipantId}"),
                    Header = header,
                    Width = new(120),
                    Binding = new Binding($"Members[{index}]")
                });
            }
            _teamId = result.Team.Id;
            _columns = members;
            if (_layoutStore is { } store)
            {
                var key = FormattableString.Invariant($"team-readout-{result.Team.Id}");
                _layout = (key, GridColumnLayout.Restore(TeamControlMatrix, store, key));
            }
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
