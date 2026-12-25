using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class MainWindow
{
    private readonly DispatcherTimer _readoutSimulationTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private (long EventId, Guid RunId, Queue<SimulationSample> Pending, int Total)? _simulation;
    private (NativeMenuItem StartOrResume, NativeMenuItem Stop, NativeMenuItem Rollback)? _nativeSimulationMenu;
    private (bool HasReadouts, bool HasSimulatedReadouts) _simulationReadoutAvailability;

    private NativeMenuItem CreateNativeTestingMenu()
    {
        var startOrResume = new NativeMenuItem("Запустити симуляцію") { IsEnabled = false };
        var stop = new NativeMenuItem("Зупинити симуляцію") { IsEnabled = false };
        var rollback = new NativeMenuItem("Відкотити тестові зчитування…") { IsEnabled = false };
        startOrResume.Click += (_, _) => StartOrResumeReadoutSimulation();
        stop.Click += (_, _) => PauseReadoutSimulation();
        rollback.Click += async (_, _) => await RollbackReadoutSimulation();
        _nativeSimulationMenu = (startOrResume, stop, rollback);
        var menu = new NativeMenu { startOrResume, stop, new NativeMenuItemSeparator(), rollback };
        menu.NeedsUpdate += (_, _) => RefreshTestingMenu();
        return new NativeMenuItem("Тестування") { Menu = menu };
    }

    private void TestingMenuOpened(object? sender, RoutedEventArgs e) => RefreshTestingMenu();

    internal void RefreshTestingMenu()
    {
        if (_event is not { } competition)
            return;

        try
        {
            var availability = _store.GetSimulationAvailability(competition.Id, _simulation?.RunId);
            _simulationReadoutAvailability = (availability.HasReadouts, availability.HasSimulatedReadouts);
            if (_simulation.HasValue && !availability.HasCurrentRun)
            {
                EndReadoutSimulation();
                if (ReadoutsPage.IsVisible)
                    RefreshJournal(competition.Id);
                else if (ParticipantsPage.IsVisible)
                    RefreshParticipantReadouts();
            }
            else
                UpdateSimulationControls();
        }
        catch (SqliteException error)
        {
            ShowError(error.Message);
        }
    }

    private void StartOrResumeSimulation(object? sender, RoutedEventArgs e) => StartOrResumeReadoutSimulation();

    private void StartOrResumeReadoutSimulation()
    {
        if (_simulation.HasValue)
            ResumeReadoutSimulation();
        else
            StartReadoutSimulation();
    }

    private void StartReadoutSimulation()
    {
        if (_event is not { } competition || _simulation.HasValue)
            return;

        Run(() =>
        {
            var entrants = _participants.Where(participant => !_excludedFromStage.Contains(participant.Id)).ToArray();
            var pending = competition switch
            {
                { IsTeamRogaine: true } => CreateTeamSimulationSamples(competition, entrants),
                { IsRelay: true } => ReadoutSimulation.CreateRelaySamples(_store.GetRelaySnapshot(competition.Id)
                    ?? throw new RegistrationException("Естафета вже недоступна."), entrants),
                _ => ReadoutSimulation.CreateSamples(_courses, _classes, entrants, Random.Shared)
            };
            var total = pending.Count;
            var first = pending.Dequeue();
            var (runId, readoutId) = _store.StartReadoutSimulation(competition.Id,
                first.CreateReadout(DateTimeOffset.Now, sequence: 0, competition.Rogaine), first.UseUnregisteredChip);
            if (pending.Count > 0)
            {
                _simulation = (competition.Id, runId, pending, total);
                _readoutSimulationTimer.Start();
            }
            ShowSection(Section.Readouts);
            RefreshJournal(competition.Id, readoutId);
        });
    }

    private Queue<SimulationSample> CreateTeamSimulationSamples(Competition competition, IReadOnlyList<ParticipantRow> entrants)
    {
        var start = TeamRogaineResults.ResolveStart(competition.Date, _store.GetTeamRogaineStart(competition.Id))
            ?? throw new RegistrationException("Задайте спільний старт у розділі «Команди» перед симуляцією.");
        return ReadoutSimulation.CreateTeamSamples(_store.GetRogaineTeams(competition.Id), _classes, _courses, entrants, start);
    }

    private void SimulationTick(object? sender, EventArgs e)
    {
        if (!_readoutSimulationTimer.IsEnabled)
            return;

        if (_simulation is not { } simulation || _event?.Id != simulation.EventId)
        {
            EndReadoutSimulation();
            return;
        }

        try
        {
            var sequence = simulation.Total - simulation.Pending.Count;
            var sample = simulation.Pending.Peek();
            var readoutId = _store.AddSimulatedReadout(simulation.EventId, simulation.RunId,
                sample.CreateReadout(DateTimeOffset.Now, sequence, _event.Rogaine), sample.UseUnregisteredChip);
            simulation.Pending.Dequeue();
            if (simulation.Pending.Count == 0)
                EndReadoutSimulation();

            if (ReadoutsPage.IsVisible)
            {
                var newest = _readouts.FirstOrDefault(readout => !readout.IsDeleted || ShowDeletedReadouts.IsChecked == true);
                var followNewest = (ReadoutsGrid.SelectedItem as ReadoutListRow)?.Readout.Id == newest?.Id;
                RefreshJournal(simulation.EventId, followNewest ? readoutId : null);
            }
            else if (ParticipantsPage.IsVisible)
                RefreshParticipantReadouts();
        }
        catch (RegistrationException error)
        {
            EndReadoutSimulation();
            if (ReadoutsPage.IsVisible)
                Run(() => RefreshJournal(simulation.EventId));
            else
            {
                RefreshTestingMenu();
                if (ParticipantsPage.IsVisible)
                    RefreshParticipantReadouts();
            }
            ShowError(error.Message);
        }
        catch (SqliteException error)
        {
            PauseReadoutSimulation();
            ShowError(error.Message);
        }
    }

    private void StopSimulation(object? sender, RoutedEventArgs e) => PauseReadoutSimulation();

    private void PauseReadoutSimulation()
    {
        _readoutSimulationTimer.Stop();
        UpdateSimulationControls();
    }

    private void ResumeReadoutSimulation()
    {
        if (_simulation is not { } active || _event?.Id != active.EventId || _readoutSimulationTimer.IsEnabled)
            return;

        Run(() =>
        {
            ShowSection(Section.Readouts);
            RefreshJournal(active.EventId);
            if (!_readouts.Any(readout => readout.SimulationRunId == active.RunId))
            {
                EndReadoutSimulation();
                throw new RegistrationException("Цей запуск симуляції вже відкочено.");
            }

            _readoutSimulationTimer.Start();
            UpdateSimulationControls();
        });
    }

    private void EndReadoutSimulation()
    {
        _readoutSimulationTimer.Stop();
        _simulation = null;
        UpdateSimulationControls();
    }

    private async void RollbackSimulation(object? sender, RoutedEventArgs e) => await RollbackReadoutSimulation();

    private Task RollbackReadoutSimulation()
    {
        if (_event is not { } competition)
            return Task.CompletedTask;

        return ShowRegistrationDialog(async () =>
        {
            var dialog = new ReadoutConfirmationDialog("Відкотити тестові зчитування",
                "Тестові зчитування цього змагання та їхні відмітки буде видалено. Реальні зчитування залишаться в журналі.",
                "Відкотити");
            if (!await dialog.ShowDialog<bool>(this) || _event?.Id != competition.Id)
                return;

            PauseReadoutSimulation();
            _store.RollbackSimulatedReadouts(competition.Id);
            EndReadoutSimulation();
            RefreshJournal(competition.Id);
            if (ParticipantsPage.IsVisible)
                RefreshParticipantReadouts();
        });
    }

    private void UpdateSimulationControls()
    {
        var running = _simulation.HasValue && _readoutSimulationTimer.IsEnabled;
        var paused = _simulation.HasValue && !running;
        var startOrResumeHeader = paused ? "Продовжити симуляцію" : "Запустити симуляцію";
        var canStart = _event is not null && !_simulationReadoutAvailability.HasReadouts && !_simulation.HasValue;
        StartOrResumeSimulationMenu.Header = startOrResumeHeader;
        StartOrResumeSimulationMenu.IsEnabled = paused || canStart;
        StopSimulationMenu.IsEnabled = running;
        RollbackSimulationMenu.IsEnabled = _simulationReadoutAvailability.HasSimulatedReadouts;
        if (_nativeSimulationMenu is { } native)
        {
            native.StartOrResume.Header = startOrResumeHeader;
            native.StartOrResume.IsEnabled = StartOrResumeSimulationMenu.IsEnabled;
            native.Stop.IsEnabled = StopSimulationMenu.IsEnabled;
            native.Rollback.IsEnabled = RollbackSimulationMenu.IsEnabled;
        }

        SimulationStatus.IsVisible = _simulation.HasValue;
        SimulationStatus.Text = _simulation is { } active
            ? $"{(paused ? "Симуляцію зупинено" : "Симуляція")} · {active.Total - active.Pending.Count} з {active.Total}" : null;
    }
}
