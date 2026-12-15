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
    private (NativeMenuItem Start, NativeMenuItem Stop, NativeMenuItem Resume, NativeMenuItem Rollback)? _nativeSimulationMenu;
    private (bool HasReadouts, bool HasSimulatedReadouts) _simulationReadoutAvailability;

    private NativeMenuItem CreateNativeTestingMenu()
    {
        var start = new NativeMenuItem("Запустити симуляцію") { IsEnabled = false };
        var stop = new NativeMenuItem("Зупинити симуляцію") { IsEnabled = false };
        var resume = new NativeMenuItem("Продовжити симуляцію") { IsEnabled = false };
        var rollback = new NativeMenuItem("Відкотити тестові зчитування…") { IsEnabled = false };
        start.Click += (_, _) => StartReadoutSimulation();
        stop.Click += (_, _) => PauseReadoutSimulation();
        resume.Click += (_, _) => ResumeReadoutSimulation();
        rollback.Click += async (_, _) => await RollbackReadoutSimulation();
        _nativeSimulationMenu = (start, stop, resume, rollback);
        var menu = new NativeMenu { start, stop, resume, new NativeMenuItemSeparator(), rollback };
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

    private void StartSimulation(object? sender, RoutedEventArgs e) => StartReadoutSimulation();

    private void StartReadoutSimulation()
    {
        if (_event is not { } competition || _simulation.HasValue)
            return;

        Run(() =>
        {
            var pending = ReadoutSimulation.CreateSamples(_courses, _classes, _participants, Random.Shared);
            var total = pending.Count;
            var first = pending.Dequeue();
            var (runId, readoutId) = _store.StartReadoutSimulation(competition.Id,
                first.CreateReadout(DateTimeOffset.Now, sequence: 0), first.UseUnregisteredChip);
            if (pending.Count > 0)
            {
                _simulation = (competition.Id, runId, pending, total);
                _readoutSimulationTimer.Start();
            }
            ShowSection(Section.Readouts);
            RefreshJournal(competition.Id, readoutId);
        });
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
                sample.CreateReadout(DateTimeOffset.Now, sequence), sample.UseUnregisteredChip);
            simulation.Pending.Dequeue();
            if (simulation.Pending.Count == 0)
                EndReadoutSimulation();

            if (ReadoutsPage.IsVisible)
            {
                var followNewest = (ReadoutsGrid.SelectedItem as ReadoutListRow)?.Readout.Id == _readouts.FirstOrDefault()?.Id;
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

    private void ResumeSimulation(object? sender, RoutedEventArgs e) => ResumeReadoutSimulation();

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
            if (!await new ReadoutRollbackDialog().ShowDialog<bool>(this) || _event?.Id != competition.Id)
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
        StartSimulationMenu.IsEnabled = _event is not null && !_simulationReadoutAvailability.HasReadouts && !_simulation.HasValue;
        StopSimulationMenu.IsEnabled = running;
        ResumeSimulationMenu.IsEnabled = paused;
        RollbackSimulationMenu.IsEnabled = _simulationReadoutAvailability.HasSimulatedReadouts;
        if (_nativeSimulationMenu is { } native)
        {
            native.Start.IsEnabled = StartSimulationMenu.IsEnabled;
            native.Stop.IsEnabled = StopSimulationMenu.IsEnabled;
            native.Resume.IsEnabled = ResumeSimulationMenu.IsEnabled;
            native.Rollback.IsEnabled = RollbackSimulationMenu.IsEnabled;
        }

        SimulationStatus.IsVisible = _simulation.HasValue;
        SimulationStatus.Text = _simulation is { } active
            ? $"{(paused ? "Симуляцію зупинено" : "Симуляція")} · {active.Total - active.Pending.Count} з {active.Total}" : null;
    }
}
