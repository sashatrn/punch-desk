using System.ComponentModel;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class RogaineTeamDialog : Window
{
    private readonly EventStore _store;
    private readonly long _eventId;
    private readonly RogaineTeam? _team;
    private readonly RogaineMemberChoice[] _members;

    internal RogaineTeamDialog(EventStore store, long eventId, RogaineTeam? team)
    {
        _store = store;
        _eventId = eventId;
        _team = team;
        var teams = store.GetRogaineTeams(eventId);
        var unavailable = teams.Where(item => item.Id != _team?.Id).SelectMany(item => item.Members)
            .Select(member => member.ParticipantId).ToHashSet();
        var selected = team?.Members.Select(member => member.ParticipantId).ToHashSet() ?? [];
        _members = store.GetParticipants(eventId).Where(row => !unavailable.Contains(row.Id))
            .Select(row => new RogaineMemberChoice(row) { IsSelected = selected.Contains(row.Id) }).ToArray();

        InitializeComponent();
        Title = team is null ? "Нова команда" : "Редагування команди";
        var usedNumbers = teams.Select(item => item.Number).ToHashSet();
        var number = team?.Number ?? Enumerable.Range(1, usedNumbers.Count + 1).First(value => !usedNumbers.Contains(value));
        TeamNumber.Text = number.ToString(CultureInfo.InvariantCulture);
        TeamName.Text = team?.Name;

        var classes = store.GetClasses(eventId).Where(group => group.CourseId > 0).ToArray();
        TeamClass.ItemsSource = classes;
        TeamClass.SelectedItem = team is null && classes.Length == 1 ? classes[0] : classes.FirstOrDefault(group => group.Id == team?.ClassId);
        MemberSearch.TextChanged += (_, _) => ApplyFilter();
        foreach (var member in _members)
            member.PropertyChanged += (_, _) => UpdateSelection();

        ApplyFilter();
        UpdateSelection();
        Opened += (_, _) => TeamName.Focus();
    }

    private void ApplyFilter()
    {
        var terms = (MemberSearch.Text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var visible = _members.Where(member => terms.All(term => member.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
            || member.Details.Contains(term, StringComparison.OrdinalIgnoreCase))).ToArray();
        MemberPicker.ItemsSource = visible;
        MembersEmpty.IsVisible = visible.Length == 0;
    }

    private void UpdateSelection() => SelectedMemberCount.Text = $"Вибрано учасників · {_members.Count(member => member.IsSelected)}";

    private async void Save(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (!int.TryParse(TeamNumber.Text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0)
                throw new RegistrationException("Введіть цілий додатний номер команди.");
            if (TeamClass.SelectedItem is not RaceClass group)
                throw new RegistrationException("Виберіть групу команди.");

            var selected = _members.Where(member => member.IsSelected).Select(member => member.Id).ToArray();
            if (selected.Length > 0 && ChangesRecordedTeam(group.Id, selected))
            {
                var dialog = new ReadoutConfirmationDialog("Перерахувати результат команди",
                    "У команди вже є зчитки. Після зміни складу або групи спільні КП й результат буде перераховано.", "Зберегти зміни");
                if (!await dialog.ShowDialog<bool>(this))
                    return;
            }
            Close(_store.SaveRogaineTeam(_eventId, _team?.Id, number, TeamName.Text, group.Id, selected));
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            Error.Text = error.Message;
            Error.IsVisible = true;
        }
    }

    private bool ChangesRecordedTeam(long classId, long[] selected)
    {
        if (_team is null)
            return false;

        var before = _team.Members.Select(member => member.ParticipantId).ToHashSet();
        if (_team.ClassId == classId && before.SetEquals(selected))
            return false;

        before.UnionWith(selected);
        return _store.GetReadouts(_eventId).Any(readout => readout.ParticipantId is long participant && before.Contains(participant));
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close();
}

internal sealed class RogaineMemberChoice(ParticipantRow participant) : INotifyPropertyChanged
{
    private bool _isSelected;
    public long Id { get; } = participant.Id;
    public string Name { get; } = $"{participant.FamilyName} {participant.GivenName}";
    public string Details { get; } = string.Join(" · ", new[] { participant.Club, participant.ClassName,
        string.IsNullOrWhiteSpace(participant.Chip) ? "Без чипа" : $"Чип {participant.Chip}" }.Where(value => !string.IsNullOrWhiteSpace(value)));

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
                return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
