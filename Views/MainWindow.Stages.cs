using Avalonia.Controls;
using Avalonia.Interactivity;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class MainWindow
{
    private NativeMenuItem? _nativeAddStage;
    private IReadOnlyList<CompetitionStage> _stages = [];
    private CompetitionStage? _stage;
    private HashSet<long> _excludedFromStage = [];
    private bool _updatingStagePicker;

    private async void AddStage(object? sender, RoutedEventArgs e) => await AddStageAsync();

    private Task AddStageAsync() => ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition || !CommitStageEdits())
            return;
        var dialog = new CompetitionDialog(_rootStore, competitionId: competition.Id);
        if (await dialog.ShowDialog<long?>(this) is not long stageId || _event?.Id != competition.Id)
            return;

        var stages = _rootStore.GetStages(competition.Id);
        OpenStage(competition, stages, stages.Single(stage => stage.Id == stageId));
        ShowSection(Section.Courses);
    });

    private void StageSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingStagePicker || _event is not { } competition || StagePicker.SelectedItem is not CompetitionStage stage || stage.Id == _stage?.Id)
            return;
        if (_dialogOpen || !CommitStageEdits() || !Run(() => OpenStage(competition, _stages, stage)))
            SetStageContext(_stages, _stage, _store);
    }

    private bool CommitStageEdits() =>
        (!StartProtocolPage.IsVisible || StartProtocolGrid.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true)) &&
        (!ParticipantsPage.IsVisible || ParticipantsGrid.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true));

    private void OpenStage(Competition competition, IReadOnlyList<CompetitionStage> stages, CompetitionStage stage)
    {
        var store = _rootStore.ForStage(stage);
        var courses = store.GetCourses(competition.Id);
        var groups = store.GetClasses(competition.Id);
        var availability = store.GetSimulationAvailability(competition.Id);
        SetStageContext(stages, stage, store);
        CourseName.Clear();
        ControlCodes.Clear();
        ClassName.Clear();
        CourseImportFeedback.IsVisible = false;
        ResetReadouts(availability.HasReadouts, availability.HasSimulatedReadouts);
        UpdateSetup(courses, groups);
        if (StartProtocolPage.IsVisible)
            RefreshStartProtocol(competition.Id);
        if (ReadoutsPage.IsVisible)
            RefreshJournal(competition.Id);
        if (ParticipantsPage.IsVisible)
            RefreshParticipantReadouts();
    }

    private void SetStageContext(IReadOnlyList<CompetitionStage> stages, CompetitionStage? stage, EventStore store)
    {
        var excluded = stages.Count > 1 && stage is not null ? store.GetExcludedStageParticipants(stage.CompetitionId).ToHashSet() : [];
        _stages = stages;
        _stage = stage;
        _store = store;
        _excludedFromStage = excluded;
        _updatingStagePicker = true;
        StagePicker.ItemsSource = stages;
        StagePicker.SelectedItem = stage;
        StagePicker.IsVisible = stages.Count > 1;
        StageParticipation.IsVisible = stages.Count > 1;
        UpdateOverallResultsMenu(stage is not null);
        UpdateStageParticipation();
        _updatingStagePicker = false;
    }

    private void UpdateStageParticipation()
    {
        var participant = ParticipantsGrid.SelectedItem as ParticipantRow;
        StageParticipation.IsEnabled = _stages.Count > 1 && participant is not null;
        StageParticipation.IsChecked = participant is not null && !_excludedFromStage.Contains(participant.Id);
    }

    private void ChangeStageParticipation(object? sender, RoutedEventArgs e)
    {
        if (_event is not { } competition || _stages.Count < 2 || ParticipantsGrid.SelectedItem is not ParticipantRow participant)
            return;

        var included = StageParticipation.IsChecked == true;
        if (Run(() => _store.SetStageParticipation(competition.Id, participant.Id, included)))
        {
            if (included)
                _excludedFromStage.Remove(participant.Id);
            else
                _excludedFromStage.Add(participant.Id);
        }
        UpdateStageParticipation();
    }

    private Competition StageReport(Competition competition) =>
        _stages.Count > 1 && _stage is { } stage ? stage.ReportCompetition(competition) : competition;

    private string StageDateFileLabel(Competition competition) => _stages.Count > 1 && _stage is { } stage
        ? $"{stage.Date:yyyy-MM-dd} · етап {stage.Number}" : $"{competition.Date:yyyy-MM-dd}";
}
