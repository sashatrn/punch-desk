using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class MainWindow
{
    private readonly Dictionary<long, TeamJournalProgress> _journalTeamByParticipant = [];
    private bool _updatingTeamJournal;
    private (long? ReadoutId, long? TeamId) _teamJournalRow;

    private void ClearTeamJournal()
    {
        _journalTeamByParticipant.Clear();
        _teamJournalRow = default;
        _updatingTeamJournal = true;
        TeamJournalPicker.ItemsSource = null;
        TeamJournalToggle.IsChecked = true;
        TeamJournalBar.IsVisible = false;
        JournalTeamDetails.IsVisible = false;
        JournalReadoutDetails.IsVisible = true;
        _updatingTeamJournal = false;
    }

    private void RefreshTeamJournal(long eventId)
    {
        if (_event?.IsTeamRogaine != true)
            return;

        var selectedId = (TeamJournalPicker.SelectedItem as TeamJournalProgress)?.Team.Id;
        var read = _readouts.Where(row => !row.IsDeleted).Select(row => row.ParticipantId).OfType<long>().ToHashSet();
        var progress = _store.GetRogaineTeams(eventId).Select(team => new TeamJournalProgress(team,
            team.Members.Count(member => read.Contains(member.ParticipantId)))).ToArray();

        _journalTeamByParticipant.Clear();
        foreach (var entry in progress)
            foreach (var member in entry.Team.Members)
                _journalTeamByParticipant.Add(member.ParticipantId, entry);

        _updatingTeamJournal = true;
        TeamJournalBar.IsVisible = progress.Length > 0;
        TeamJournalPicker.ItemsSource = progress;
        TeamJournalPicker.SelectedItem = progress.FirstOrDefault(item => item.Team.Id == selectedId) ?? progress.FirstOrDefault();
        _updatingTeamJournal = false;
    }

    private TeamJournalProgress? FindJournalTeam(CardReadout readout) => readout.ParticipantId is long id
        ? _journalTeamByParticipant.GetValueOrDefault(id) : null;

    private bool ShowTeamForJournalRow(ReadoutListRow? row)
    {
        var selection = (row?.Readout.Id, row?.Team?.Team.Id);
        if (_teamJournalRow != selection)
        {
            _teamJournalRow = selection;
            _updatingTeamJournal = true;
            if (row?.Team is { } team)
                TeamJournalPicker.SelectedItem = team;
            TeamJournalToggle.IsChecked = row is null || row.Team is not null;
            _updatingTeamJournal = false;
        }
        return ShowSelectedJournalTeam();
    }

    private bool ShowSelectedJournalTeam()
    {
        if (TeamJournalToggle.IsChecked != true || _event is not { IsTeamRogaine: true } competition
            || TeamJournalPicker.SelectedItem is not TeamJournalProgress entry)
        {
            JournalTeamDetails.IsVisible = false;
            JournalReadoutDetails.IsVisible = true;
            return false;
        }

        JournalTeamDetails.IsVisible = true;
        JournalReadoutDetails.IsVisible = false;
        try
        {
            JournalTeamDetails.ShowResult(_store.GetTeamRogaineResult(competition.Id, entry.Team.Id));
        }
        catch (Exception error) when (error is SqliteException or RegistrationException)
        {
            JournalTeamDetails.ShowResult(null);
            ShowError(error.Message);
        }
        return true;
    }

    private void TeamJournalSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingTeamJournal || TeamJournalPicker.SelectedItem is not TeamJournalProgress)
            return;
        if (TeamJournalToggle.IsChecked != true)
            TeamJournalToggle.IsChecked = true;
        else
            ShowSelectedJournalTeam();
    }

    private void TeamJournalModeChanged(object? sender, RoutedEventArgs e)
    {
        if (!_updatingTeamJournal && _event?.IsTeamRogaine == true && !ShowSelectedJournalTeam())
        {
            if (ReadoutsGrid.SelectedItem is ReadoutListRow row)
                DisplayReadout(JournalReadoutDetails, row.Readout);
            else
                ShowEmptyJournalDetails();
        }
    }
}

internal sealed record TeamJournalProgress(RogaineTeam Team, int Readouts)
{
    public string Label => $"№ {Team.Number} {Team.Name} · {Readouts} із {Team.MemberCount}";
}
