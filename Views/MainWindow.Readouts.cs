using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;
using PunchDesk.Reports;

namespace PunchDesk.Views;

public partial class MainWindow
{
    private const double ReadoutPanelMinWidth = 280;
    private GridLength _participantReadoutWidth = new(3, GridUnitType.Star);
    private GridLength _journalReadoutWidth = new(3, GridUnitType.Star);
    private IReadOnlyList<CardReadout> _readouts = [];
    private bool _refreshingJournalSelection;
    private readonly Dictionary<long, (RelayResult Result, RelayLegResult Leg)> _relayJournal = [];

    private void SetParticipantReadoutPanelVisible(bool visible) =>
        SetReadoutPanelVisible(ParticipantReadoutLayout, ParticipantReadoutPanel, visible, ref _participantReadoutWidth);

    private void UpdateJournalReadoutPanel() =>
        SetReadoutPanelVisible(JournalReadoutLayout, JournalReadoutPanel, JournalReadoutToggle.IsChecked == true,
            ref _journalReadoutWidth);

    private static void SetReadoutPanelVisible(Grid layout, Control panel, bool visible, ref GridLength expandedWidth)
    {
        if (panel.IsVisible == visible)
            return;

        var column = layout.ColumnDefinitions[Grid.GetColumn(panel)];
        if (!visible)
            expandedWidth = column.Width;

        column.MinWidth = visible ? ReadoutPanelMinWidth : 0;
        column.Width = visible ? expandedWidth : new GridLength(0);
        panel.IsVisible = visible;
    }

    private void ResetReadouts(bool hasReadouts = false, bool hasSimulatedReadouts = false)
    {
        _readouts = [];
        _relayJournal.Clear();
        ClearTeamJournal();
        _simulationReadoutAvailability = (hasReadouts, hasSimulatedReadouts);
        EndReadoutSimulation();
        ReadoutSearch.Clear();
        UnlinkedReadoutsOnly.IsChecked = false;
        ShowDeletedReadouts.IsChecked = false;
        ApplyReadoutFilters();
        SetParticipantReadoutPanelVisible(false);
        ParticipantReadoutHistory.ItemsSource = null;
    }

    private void RefreshJournal(long eventId, long? select = null)
    {
        _readouts = _store.GetReadouts(eventId, includeDeleted: true);
        _simulationReadoutAvailability = (_readouts.Count > 0, _readouts.Any(readout => readout.SimulationRunId.HasValue));
        if (ReadoutsPage.IsVisible)
        {
            _relayJournal.Clear();
            if (_event?.IsRelay == true && _store.GetRelaySnapshot(eventId) is { } snapshot)
                foreach (var result in snapshot.Teams)
                    foreach (var leg in result.Legs)
                        if (leg.Member is { } member)
                            _relayJournal.Add(member.ParticipantId, (result, leg));
            RefreshTeamJournal(eventId);
            ApplyReadoutFilters(select);
        }
        UpdateSimulationControls();
    }

    private void ApplyReadoutFilters(long? select = null)
    {
        var selectedId = select ?? (ReadoutsGrid.SelectedItem as ReadoutListRow)?.Readout.Id;
        var terms = SearchTerms(ReadoutSearch.Text);
        var onlyUnlinked = UnlinkedReadoutsOnly.IsChecked == true;
        var showDeleted = ShowDeletedReadouts.IsChecked == true;
        var timeCutoffs = _courses.ToDictionary(course => course.Id, course => ReadoutAssessment.GetTimeCutoff(course, _event?.Rogaine));
        var rows = _readouts
            .Where(readout => showDeleted || !readout.IsDeleted)
            .Where(readout => !onlyUnlinked || readout.ParticipantId is null)
            .Select(readout => new ReadoutListRow(readout,
                _event?.HasTeams != true && readout.CourseId is long id ? timeCutoffs.GetValueOrDefault(id) : null,
                FindJournalTeam(readout), RelayProgressLabel(readout)))
            .Where(row => MatchesParticipantSearch(terms, row.Readout.ParticipantName, chip: row.ChipLabel))
            .ToArray();

        ReadoutsEmpty.Text = _readouts.Count == 0 ? "Зчитувань ще немає." : "За цими умовами зчитувань немає.";
        ReadoutsEmpty.IsVisible = rows.Length == 0;
        var selection = rows.FirstOrDefault(row => row.Readout.Id == selectedId) ?? rows.FirstOrDefault();
        _refreshingJournalSelection = true;
        try
        {
            ReadoutsGrid.ItemsSource = rows;
            if (selection is not null)
                ReadoutsGrid.SelectedItem = selection;
            else
                ReadoutsGrid.SelectedIndex = -1;
        }
        finally
        {
            _refreshingJournalSelection = false;
        }
        UpdateJournalDetails(selection);
    }

    private void ShowEmptyJournalDetails()
    {
        var status = _readouts.Count == 0 ? "Деталі з’являться після першої зчитки."
            : ReadoutsEmpty.IsVisible ? "Змініть пошук або фільтри, щоб побачити потрібну зчитку."
            : "Виберіть зчитку в журналі.";
        JournalReadoutDetails.ShowEmpty("Зчитування чипа", status);
        LinkReadoutPanel.IsVisible = false;
        PrintJournalSplitsButton.IsVisible = false;
        SwapReadoutChipsButton.IsVisible = false;
        ChangeReadoutStateButton.IsVisible = false;
        MoveReadoutStageButton.IsVisible = false;
    }

    private void JournalReadoutSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (!_refreshingJournalSelection)
            UpdateJournalDetails(ReadoutsGrid.SelectedItem as ReadoutListRow);
    }

    private void UpdateJournalDetails(ReadoutListRow? row)
    {
        var relay = row?.Readout.ParticipantId is long memberId && _relayJournal.TryGetValue(memberId, out var value)
            ? value.Result : null;
        RelayJournalStatus.IsVisible = relay is not null;
        RelayJournalStatus.Text = relay is null ? null : $"№ {relay.Team.Number} · {relay.Team.Name} · {relay.ReadCount}/{relay.Legs.Count}\n{relay.Status}\n" +
            string.Join("\n", relay.Legs.Select(leg => $"{leg.Number}. {leg.Member?.Name ?? "—"} · {leg.Status}"));
        if (row is null)
        {
            ShowEmptyJournalDetails();
            ShowTeamForJournalRow(null);
            return;
        }

        if (!ShowTeamForJournalRow(row))
            DisplayReadout(JournalReadoutDetails, row.Readout);
        PrintJournalSplitsButton.IsVisible = row.Readout is { ParticipantId: not null, IsDeleted: false };
        SwapReadoutChipsButton.IsVisible = CurrentReadoutOwner(_participants, row.Readout) is not null
            && _participants.Any(participant => participant.Id != row.Readout.ParticipantId && EventStore.ParseChip(participant.Chip).HasValue);
        ChangeReadoutStateButton.IsVisible = true;
        MoveReadoutStageButton.IsVisible = _stages.Count > 1 && row.Readout is { IsDeleted: false, SimulationRunId: null };
        ChangeReadoutStateButton.Content = row.Readout.IsDeleted ? "Відновити зчитку" : "Видалити зчитку…";
        LinkReadoutPanel.IsVisible = row.Readout is { ParticipantId: null, IsDeleted: false };
        if (LinkReadoutPanel.IsVisible)
        {
            var owner = FindChipOwner(_participants, row.Readout.Chip);
            LinkReadoutButton.Content = owner is null ? "Вибрати учасника…" : "Прив’язати зчитування";
            LinkReadoutButton.IsEnabled = _participants.Count > 0;
            AddReadoutParticipantButton.IsVisible = owner is null;
            AddReadoutParticipantButton.IsEnabled = _classes.Count > 0;
            LinkReadoutHint.Text = owner is not null
                ? $"Учасник із цим чипом: {ParticipantName(owner)}"
                : _classes.Count == 0 ? "Щоб створити учасника, спочатку додайте групу."
                : $"Чип {row.Readout.Chip} не зареєстровано.";
        }
    }

    private string? RelayProgressLabel(CardReadout readout) =>
        readout.ParticipantId is long id && _relayJournal.TryGetValue(id, out var entry)
            ? $"№ {entry.Result.Team.Number} · етап {entry.Leg.Number} · {entry.Result.ReadCount}/{entry.Result.Legs.Count}" : null;

    private async void MoveSelectedReadoutToStage(object? sender, RoutedEventArgs e) => await ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition || _stage is not { } source ||
            ReadoutsGrid.SelectedItem is not ReadoutListRow { Readout: { IsDeleted: false, SimulationRunId: null } readout })
            return;

        var destinations = _stages.Where(stage => stage.Id != source.Id).ToArray();
        if (destinations.Length == 0)
            return;

        var dialog = new ReadoutConfirmationDialog("Перенести зчитку",
            $"Зчитку чипа {readout.Chip} буде перенесено з етапу «{source.Name}». Результати обох етапів оновляться.",
            "Перенести", "Етап призначення", destinations.Select(stage => stage.DisplayName).ToArray());
        if (await dialog.ShowDialog<bool>(this) && dialog.DestinationIndex >= 0 && _event?.Id == competition.Id && _stage?.Id == source.Id)
        {
            _store.MoveReadoutToStage(competition.Id, readout.Id, destinations[dialog.DestinationIndex].Id);
            RefreshJournal(competition.Id);
        }
    });

    private void StyleJournalRow(object? sender, DataGridRowEventArgs e) =>
        e.Row.Classes.Set("deleted", e.Row.DataContext is ReadoutListRow { Readout.IsDeleted: true });

    private async void SwapSelectedReadoutChips(object? sender, RoutedEventArgs e)
    {
        if (_event is not { } competition || ReadoutsGrid.SelectedItem is not ReadoutListRow row)
            return;

        await ShowRegistrationDialog(async () =>
        {
            var first = row.Readout;
            var participants = _store.GetParticipants(competition.Id);
            var firstOwner = CurrentReadoutOwner(participants, first)
                ?? throw new RegistrationException("Чип уже призначено іншому учаснику. Оновіть вибір у журналі.");
            var candidates = participants.Where(participant => participant.Id != firstOwner.Id
                && EventStore.ParseChip(participant.Chip).HasValue).ToArray();
            if (candidates.Length == 0)
                throw new RegistrationException("Для обміну потрібен ще один учасник із призначеним чипом.");

            var picker = new ReadoutParticipantPickerDialog(candidates, first.Chip, forChipSwap: true);
            if (await picker.ShowDialog<ParticipantRow?>(this) is not { } other || _event?.Id != competition.Id)
                return;

            var otherChip = EventStore.ParseChip(other.Chip);
            var otherReadouts = _store.GetReadouts(competition.Id, other.Id).Where(readout => readout.Chip == otherChip).ToArray();
            var confirmation = new ReadoutChipSwapDialog(firstOwner, first, other, otherReadouts);
            if (!await confirmation.ShowDialog<bool>(this) || _event?.Id != competition.Id)
                return;

            _store.SwapReadoutChips(competition.Id, first, other, otherReadouts.Select(readout => readout.Id).ToArray(),
                confirmation.OtherReadoutId);
            RefreshLinkedReadout(competition.Id, first.Id, other.Id);
        });
    }

    private async void ChangeSelectedReadoutState(object? sender, RoutedEventArgs e)
    {
        if (_event is not { } competition || ReadoutsGrid.SelectedItem is not ReadoutListRow row)
            return;

        await ShowRegistrationDialog(async () =>
        {
            var delete = !row.Readout.IsDeleted;
            if (delete)
            {
                var dialog = new ReadoutConfirmationDialog("Видалити зчитку",
                    $"Видалити зчитку чипа {row.ChipLabel} від {row.ReceivedLabel}? Вона зникне з результатів. Її можна буде відновити в журналі.",
                    "Видалити");
                if (!await dialog.ShowDialog<bool>(this) || _event?.Id != competition.Id)
                    return;
            }

            _store.SetReadoutDeleted(competition.Id, row.Readout.Id, delete);
            RefreshJournal(competition.Id, row.Readout.Id);
        });
    }

    private async void LinkSelectedReadout(object? sender, RoutedEventArgs e)
    {
        if (_event is not { } competition || SelectedUnlinkedReadout() is not { } readout)
            return;

        await ShowRegistrationDialog(async () =>
        {
            var participants = _store.GetParticipants(competition.Id);
            if (FindChipOwner(participants, readout.Chip) is { } owner)
            {
                _store.LinkReadout(competition.Id, readout.Id, owner.Id);
                RefreshLinkedReadout(competition.Id, readout.Id, owner.Id);
                return;
            }

            if (participants.Count == 0)
                throw new RegistrationException("У цьому змаганні ще немає учасників.");

            var dialog = new ReadoutParticipantPickerDialog(participants, readout.Chip);
            if (await dialog.ShowDialog<ParticipantRow?>(this) is { } participant && _event?.Id == competition.Id)
            {
                _store.AssignReadoutChip(competition.Id, readout.Id, participant.Id, EventStore.ParseChip(participant.Chip));
                RefreshLinkedReadout(competition.Id, readout.Id, participant.Id);
            }
        });
    }

    private async void AddReadoutParticipant(object? sender, RoutedEventArgs e)
    {
        if (_event is not { } competition || SelectedUnlinkedReadout() is not { } readout)
            return;

        await ShowRegistrationDialog(async () =>
        {
            var classes = _store.GetClasses(competition.Id);
            if (classes.Count == 0)
                throw new RegistrationException("Щоб створити учасника, спочатку додайте групу.");

            var dialog = new ParticipantDialog(_store, competition.Id, classes, readout, competition.HasTeams);
            if (await dialog.ShowDialog<bool>(this) && _event?.Id == competition.Id)
                RefreshLinkedReadout(competition.Id, readout.Id);
        });
    }

    private CardReadout? SelectedUnlinkedReadout() =>
        ReadoutsGrid.SelectedItem is ReadoutListRow { Readout: { ParticipantId: null, IsDeleted: false } readout } ? readout : null;

    private static ParticipantRow? FindChipOwner(IReadOnlyList<ParticipantRow> participants, int chip) =>
        participants.FirstOrDefault(participant => EventStore.ParseChip(participant.Chip) == chip);

    private static ParticipantRow? CurrentReadoutOwner(IReadOnlyList<ParticipantRow> participants, CardReadout readout) =>
        readout.IsDeleted || readout.ParticipantId is not long id ? null
            : participants.FirstOrDefault(participant => participant.Id == id && EventStore.ParseChip(participant.Chip) == readout.Chip);

    private void RefreshLinkedReadout(long eventId, long readoutId, long? participantId = null)
    {
        RefreshParticipants(eventId, participantId);
        RefreshJournal(eventId, readoutId);
    }

    private void ParticipantSelected(object? sender, SelectionChangedEventArgs e)
    {
        UpdateStageParticipation();
        if (IsChipAssignment)
            ResetSiTarget();
        else
            UpdateSiStrip();
        RefreshParticipantReadouts();
    }

    private void RefreshParticipantReadouts()
    {
        if (_event is not { } competition || ParticipantReadoutToggle.IsChecked != true
            || ParticipantsGrid.SelectedItem is not ParticipantRow participant)
        {
            SetParticipantReadoutPanelVisible(false);
            return;
        }

        SetParticipantReadoutPanelVisible(true);
        var history = ParticipantReadoutHistory;
        var selectedId = (history.SelectedItem as ReadoutListRow)?.Readout.Id;
        try
        {
            var rows = _store.GetReadouts(competition.Id, participant.Id).Select(readout => new ReadoutListRow(readout)).ToArray();
            history.ItemsSource = rows;
            history.IsVisible = rows.Length > 1;
            var selection = rows.FirstOrDefault(row => row.Readout.Id == selectedId) ?? rows.FirstOrDefault();
            PrintParticipantSplitsButton.IsVisible = selection is not null;
            if (selection is null)
                ParticipantReadoutDetails.ShowEmpty(ParticipantName(participant), "Немає зчитування");
            else if (ReferenceEquals(history.SelectedItem, selection))
                DisplayReadout(ParticipantReadoutDetails, selection.Readout);
            else
                history.SelectedItem = selection;
        }
        catch (SqliteException error)
        {
            history.ItemsSource = null;
            history.IsVisible = false;
            PrintParticipantSplitsButton.IsVisible = false;
            ParticipantReadoutDetails.ShowEmpty(ParticipantName(participant), "Не вдалося завантажити зчитування");
            ShowError(error.Message);
        }
    }

    private void ParticipantReadoutSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (ParticipantReadoutHistory.SelectedItem is ReadoutListRow row)
            DisplayReadout(ParticipantReadoutDetails, row.Readout);
    }

    private void DisplayReadout(ReadoutDetails details, CardReadout readout)
    {
        if (_event is not { } competition)
            return;

        try
        {
            var punches = _store.GetReadoutPunches(competition.Id, readout.Id);
            var course = _courses.FirstOrDefault(course => course.Id == readout.CourseId);
            if (competition.IsRelay)
                readout = _store.WithRelayStart(competition.Id, readout);
            var points = competition.Rogaine is null ? null : _store.GetRogainePoints(competition.Id);
            details.ShowReadout(readout, punches, course, competition.Rogaine, points, teamMode: competition.IsTeamRogaine);
        }
        catch (SqliteException error)
        {
            details.ShowEmpty("Зчитування чипа", "Не вдалося завантажити відмітки");
            ShowError(error.Message);
        }
    }

    private static string ParticipantName(ParticipantRow participant) => $"{participant.FamilyName} {participant.GivenName}";
}

internal sealed class ReadoutListRow(CardReadout readout, TimeSpan? timeCutoff = null, TeamJournalProgress? team = null,
    string? relayProgress = null)
{
    public CardReadout Readout { get; } = readout;
    public string ReceivedLabel => Readout.ReceivedAt.ToLocalTime().ToString("dd.MM HH:mm:ss", CultureInfo.InvariantCulture);
    public string ChipLabel => Readout.Chip.ToString(CultureInfo.InvariantCulture);
    public string SourceLabel => Readout.SimulationRunId.HasValue ? "Тестове" : "Реальне";
    public string ParticipantLabel => Readout.ParticipantName ?? "Без учасника";
    public TeamJournalProgress? Team { get; } = team;
    public string? TeamProgressLabel => Team?.Label ?? relayProgress;
    public string? DisqualificationLabel => Readout is { ParticipantId: not null, CourseId: not null }
        && Readout.Finish - Readout.Start > timeCutoff
        ? StageResultsReport.StatusLabel(ReadoutStatus.Disqualified) : null;
    public string ClassLabel => Readout.ClassName ?? "—";
    public int PunchCount => Readout.PunchCount;
    public string HistoryLabel => Readout.ReceivedAt.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss", CultureInfo.InvariantCulture)
        + (Readout.SimulationRunId.HasValue ? " · Тестове" : "");
}
