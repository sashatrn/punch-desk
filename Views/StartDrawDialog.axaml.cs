using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

internal sealed class StartDrawGroup(long id, string name, int count) : INotifyPropertyChanged
{
    private bool _isSelected;

    public long Id { get; } = id;
    public string Name { get; } = name;
    public int Count { get; } = count;
    public string Label => $"{Name} · {Count}";
    public bool CanRaisePriority { get; private set; }
    public bool CanLowerPriority { get; private set; }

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

    internal void SetPriorityLimits(bool canRaise, bool canLower)
    {
        CanRaisePriority = canRaise;
        CanLowerPriority = canLower;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanRaisePriority)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanLowerPriority)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

internal sealed record StartGroupWindow(string Group, TimeOnly First, TimeOnly Last)
{
    public string FirstLabel => StartDraw.FormatTime(First);
    public string LastLabel => StartDraw.FormatTime(Last);
}

internal sealed class StartPreviewRow(StartProtocolEntry entry, TimeOnly time) : INotifyPropertyChanged
{
    private string _timeText = StartDraw.FormatTime(time);

    internal long ParticipantId => entry.ParticipantId;
    internal long GroupId => entry.GroupId;
    internal TimeOnly? ParsedTime => StartDraw.TryParseTime(TimeText, out var time) ? time : null;
    public string Participant => entry.Participant;
    public string Group => entry.Group;
    public string Club => entry.Club;

    public string TimeText
    {
        get => _timeText;
        set
        {
            if (_timeText == value)
                return;
            _timeText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TimeText)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class StartDrawDialog : Window
{
    private readonly EventStore _store;
    private readonly StartProtocol _protocol;
    private readonly IReadOnlyList<string> _savedConflicts;
    private readonly bool _automatic;
    private readonly ObservableCollection<StartDrawGroup> _groupPriority = [];
    private bool _changingAllGroups;
    private StartPreviewRow[] _rows = [];
    private HashSet<long> _groups = [];
    private int _parallelLimit;
    private int? _minimumGroupIntervalSeconds;

    internal StartDrawDialog(EventStore store, Competition competition, bool automatic)
    {
        _store = store;
        _protocol = store.GetStartProtocol(competition.Id);
        _savedConflicts = StartDraw.FindConflicts(_protocol, [], _protocol.ParallelLimit, _protocol.SeparateSharedFirstControl);
        _automatic = automatic;
        InitializeComponent();
        GridColumnLayout.Attach(this, Preview, store, automatic ? "automatic-start-draw" : "manual-start-draw");
        GridColumnLayout.Attach(this, GroupWindows, store, "start-draw-group-windows");
        Title = Heading.Text = automatic ? "Автоматичне жеребкування" : "Ручне жеребкування групи";
        GroupLabel.Text = automatic ? "Групи" : "Група";
        AutomaticGroupsPanel.IsVisible = automatic;
        SelectedGroupCount.IsVisible = automatic;
        StartParametersHeading.IsVisible = automatic;
        Groups.IsVisible = !automatic;
        SlotSettings.IsVisible = automatic;
        CompactStart.IsVisible = automatic;
        SeparateSharedFirstControl.IsVisible = automatic;
        SeparateSharedFirstControl.IsChecked = _protocol.SeparateSharedFirstControl;
        SwapActions.IsVisible = !automatic;
        var groups = _protocol.Entries.GroupBy(entry => entry.GroupId)
            .Select(group => new StartDrawGroup(group.Key, group.First().Group, group.Count()));
        if (automatic)
        {
            var priority = StartDraw.PriorityPositions(_protocol.GroupPriority);
            foreach (var group in groups.OrderBy(group => priority.GetValueOrDefault(group.Id, int.MaxValue))
                         .ThenByDescending(group => group.Count).ThenBy(group => group.Id))
            {
                _groupPriority.Add(group);
                group.PropertyChanged += GroupSelectionChanged;
            }
            UpdatePriorityButtons();
            AutomaticGroups.ItemsSource = _groupPriority;
            ToggleAllGroups.IsEnabled = _groupPriority.Count > 0;
        }
        else
        {
            Groups.ItemsSource = groups.ToArray();
            Groups.SelectedIndex = 0;
        }
        ParallelLimit.Value = _protocol.ParallelLimit;

        Groups.SelectionChanged += (_, _) => ResetPreview();
        FirstStart.TextChanged += (_, _) => ResetPreview();
        SlotMinutes.ValueChanged += (_, _) => ResetPreview();
        IntervalMinutes.ValueChanged += (_, _) => ResetPreview();
        CompactStart.IsCheckedChanged += (_, _) =>
        {
            IntervalLabel.Text = CompactStart.IsChecked == true ? "Мін. інтервал у групі, хв" : "Інтервал у групі, хв";
            AutomationProperties.SetName(IntervalMinutes, IntervalLabel.Text);
            ResetPreview();
        };
        ParallelLimit.ValueChanged += (_, _) => ResetPreview();
        SeparateSharedFirstControl.IsCheckedChanged += (_, _) => ResetPreview();
        Preview.SelectionChanged += (_, _) => UpdateSwapButtons();
        if (automatic)
            UpdateGroupSelection();
        else
            ResetPreview();
    }

    private void GroupSelectionChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!_changingAllGroups && args.PropertyName == nameof(StartDrawGroup.IsSelected))
            UpdateGroupSelection();
    }

    private void ToggleGroupSelection(object? sender, RoutedEventArgs args)
    {
        var select = _groupPriority.Any(group => !group.IsSelected);
        _changingAllGroups = true;
        foreach (var group in _groupPriority)
            group.IsSelected = select;
        _changingAllGroups = false;
        UpdateGroupSelection();
    }

    private void UpdateGroupSelection()
    {
        var selected = _groupPriority.Count(group => group.IsSelected);
        SelectedGroupCount.Text = $"Вибрано {selected} з {_groupPriority.Count}";
        ToggleAllGroups.IsChecked = selected == 0 ? false : selected == _groupPriority.Count ? true : null;
        GenerateButton.IsEnabled = selected > 0;
        ResetPreview();
    }

    private long[] GroupPriority() => _groupPriority.Select(group => group.Id).ToArray();

    private void RaiseGroupPriority(object? sender, RoutedEventArgs args) => MoveGroupPriority(sender, -1);

    private void LowerGroupPriority(object? sender, RoutedEventArgs args) => MoveGroupPriority(sender, 1);

    private void MoveGroupPriority(object? sender, int offset)
    {
        if (sender is not Button { CommandParameter: StartDrawGroup group })
            return;

        var index = _groupPriority.IndexOf(group);
        var destination = index + offset;
        if (index < 0 || destination < 0 || destination >= _groupPriority.Count)
            return;

        _groupPriority.Move(index, destination);
        UpdatePriorityButtons();
        ResetPreview();
    }

    private void UpdatePriorityButtons()
    {
        for (var index = 0; index < _groupPriority.Count; index++)
            _groupPriority[index].SetPriorityLimits(index > 0, index < _groupPriority.Count - 1);
    }

    private void ResetPreview()
    {
        foreach (var row in _rows)
            row.PropertyChanged -= TimeEdited;
        _rows = [];
        Preview.ItemsSource = _rows;
        GroupWindows.ItemsSource = Array.Empty<StartGroupWindow>();
        GroupWindowsPanel.IsVisible = false;
        PreviewSummary.Text = _automatic ? "Виберіть групи й розрахуйте стартові часи." : "Задайте параметри старту групи.";
        ShowProblems(_savedConflicts);
        ApplyButton.IsEnabled = false;
        UpdateSwapButtons();
    }

    private void Generate(object? sender, RoutedEventArgs args)
    {
        ResetPreview();
        try
        {
            if (!StartDraw.TryParseTime(FirstStart.Text, out var first))
                throw new RegistrationException("Вкажіть перший старт у форматі ГГ:ХХ або ГГ:ХХ:СС.");
            var interval = ReadDurationSeconds(IntervalMinutes, "Вкажіть додатний інтервал у хвилинах.");
            int? slot = _automatic ? ReadDurationSeconds(SlotMinutes, "Вкажіть додатний крок сітки у хвилинах.") : null;
            _parallelLimit = ReadInteger(ParallelLimit, "Вкажіть цілий додатний ліміт одночасних стартів.");
            var selected = _automatic ? _groupPriority.Where(group => group.IsSelected) : Groups.SelectedItems!.OfType<StartDrawGroup>();
            _groups = selected.Select(group => group.Id).ToHashSet();
            var compact = CompactStart.IsChecked == true;
            _minimumGroupIntervalSeconds = compact ? interval : null;
            var assignments = StartDraw.Generate(_protocol, _groups, first, interval, slot, _parallelLimit, Random.Shared,
                SeparateSharedFirstControl.IsChecked == true, compact, GroupPriority());
            var entries = _protocol.Entries.ToDictionary(entry => entry.ParticipantId);
            _rows = assignments.Select(assignment => new StartPreviewRow(entries[assignment.ParticipantId], assignment.Time)).ToArray();
            foreach (var row in _rows)
                row.PropertyChanged += TimeEdited;
            Preview.ItemsSource = _rows;
            ValidatePreview();
        }
        catch (RegistrationException error)
        {
            ShowProblems([error.Message, .. _savedConflicts]);
        }
    }

    private static int ReadInteger(NumericUpDown input, string error) =>
        input.Value is { } number && number >= input.Minimum && number <= input.Maximum && number == decimal.Truncate(number)
            ? (int)number : throw new RegistrationException(error);

    private static int ReadDurationSeconds(NumericUpDown input, string error) =>
        input.Value is { } minutes && minutes >= input.Minimum && minutes <= input.Maximum
            ? (int)decimal.Round(minutes * 60, MidpointRounding.AwayFromZero) : throw new RegistrationException(error);

    private void TimeEdited(object? sender, PropertyChangedEventArgs args) => ValidatePreview();

    private StartAssignment[]? ValidatePreview()
    {
        if (_rows.Length == 0)
            return null;

        var invalid = new List<string>();
        var assignments = new List<StartAssignment>(_rows.Length);
        foreach (var row in _rows)
        {
            if (row.ParsedTime is { } time)
                assignments.Add(new StartAssignment(row.ParticipantId, time));
            else
                invalid.Add($"{row.Participant} — введіть час у форматі ГГ:ХХ або ГГ:ХХ:СС.");
        }

        if (invalid.Count == 0)
        {
            var first = StartDraw.FormatTime(assignments.Min(assignment => assignment.Time));
            var last = StartDraw.FormatTime(assignments.Max(assignment => assignment.Time));
            var replaced = _protocol.Entries.Count(entry => _groups.Contains(entry.GroupId) && entry.Time.HasValue);
            PreviewSummary.Text = $"Учасників: {_rows.Length} · Старт: {first}–{last}" +
                                  (replaced > 0 ? $" · Буде замінено часів: {replaced}" : "");
            GroupWindows.ItemsSource = _rows.GroupBy(row => row.GroupId)
                .Select(group => new StartGroupWindow(group.First().Group, group.Min(row => row.ParsedTime!.Value),
                    group.Max(row => row.ParsedTime!.Value)))
                .OrderBy(window => window.First).ThenBy(window => window.Group).ToArray();
        }

        GroupWindowsPanel.IsVisible = invalid.Count == 0;
        var conflicts = StartDraw.FindConflicts(_protocol, assignments, _parallelLimit,
            SeparateSharedFirstControl.IsChecked == true, _minimumGroupIntervalSeconds, _groups);
        ShowProblems([.. invalid, .. conflicts]);
        ApplyButton.IsEnabled = invalid.Count == 0;
        UpdateSwapButtons();
        return invalid.Count == 0 ? assignments.ToArray() : null;
    }

    private void ShowProblems(IReadOnlyList<string> problems)
    {
        Problems.ItemsSource = problems;
        ProblemsPanel.IsVisible = problems.Count > 0;
    }

    private void UpdateSwapButtons()
    {
        var ordered = ChronologicalRows();
        var index = Array.IndexOf(ordered, Preview.SelectedItem);
        MoveEarlierButton.IsEnabled = index > 0;
        MoveLaterButton.IsEnabled = index >= 0 && index < ordered.Length - 1;
    }

    private StartPreviewRow[] ChronologicalRows() => _automatic ? [] : _rows
        .Select(row => (Row: row, Time: row.ParsedTime)).Where(item => item.Time.HasValue)
        .OrderBy(item => item.Time).Select(item => item.Row).ToArray();

    private void MoveEarlier(object? sender, RoutedEventArgs args) => Swap(-1);
    private void MoveLater(object? sender, RoutedEventArgs args) => Swap(1);

    private void Swap(int offset)
    {
        if (!Preview.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true) || Preview.SelectedItem is not StartPreviewRow selected)
            return;

        var ordered = ChronologicalRows();
        var index = Array.IndexOf(ordered, selected);
        var destination = index + offset;
        if (index < 0 || destination < 0 || destination >= ordered.Length)
            return;

        var neighbor = ordered[destination];
        selected.PropertyChanged -= TimeEdited;
        neighbor.PropertyChanged -= TimeEdited;
        (selected.TimeText, neighbor.TimeText) = (neighbor.TimeText, selected.TimeText);
        selected.PropertyChanged += TimeEdited;
        neighbor.PropertyChanged += TimeEdited;
        Preview.ItemsSource = ChronologicalRows().Concat(_rows.Where(row => row.ParsedTime is null)).ToArray();
        Preview.SelectedItem = selected;
        ValidatePreview();
    }

    private void Apply(object? sender, RoutedEventArgs args)
    {
        if (!Preview.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true) || ValidatePreview() is not { } assignments)
            return;

        try
        {
            _store.SaveStartProtocol(_protocol, _groups, assignments, _parallelLimit,
                SeparateSharedFirstControl.IsChecked == true, _minimumGroupIntervalSeconds, _automatic ? GroupPriority() : null);
            Close(true);
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            ShowProblems([error.Message, .. Problems.ItemsSource!.Cast<string>()]);
        }
    }

    private void Cancel(object? sender, RoutedEventArgs args) => Close(false);
}
