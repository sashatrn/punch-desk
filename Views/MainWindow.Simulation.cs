using Avalonia.Interactivity;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class MainWindow
{
    private readonly DispatcherTimer _readoutSimulationTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private (long EventId, Guid RunId, Queue<SimulationSample> Pending, int Total)? _simulation;

    private void StartSimulation(object? sender, RoutedEventArgs e)
    {
        if (_event is not { } competition || _simulation.HasValue)
            return;

        Run(() =>
        {
            var pending = ReadoutSimulation.CreateSamples(_courses, _classes, _participants);
            var total = pending.Count;
            var first = pending.Dequeue().CreateReadout(DateTimeOffset.Now, sequence: 0);
            var (runId, readoutId) = _store.StartReadoutSimulation(competition.Id, first);
            if (pending.Count > 0)
            {
                _simulation = (competition.Id, runId, pending, total);
                _readoutSimulationTimer.Start();
            }
            RefreshJournal(competition.Id, readoutId);
        });
    }

    private void SimulationTick(object? sender, EventArgs e)
    {
        if (_simulation is not { } simulation || _event?.Id != simulation.EventId)
        {
            StopReadoutSimulation();
            return;
        }

        try
        {
            var sequence = simulation.Total - simulation.Pending.Count;
            var sample = simulation.Pending.Dequeue();
            var readoutId = _store.AddSimulatedReadout(simulation.EventId, simulation.RunId,
                sample.CreateReadout(DateTimeOffset.Now, sequence));
            if (simulation.Pending.Count == 0)
                StopReadoutSimulation();

            if (ReadoutsPage.IsVisible)
            {
                var followNewest = (ReadoutsGrid.SelectedItem as ReadoutListRow)?.Readout.Id == _readouts.FirstOrDefault()?.Id;
                RefreshJournal(simulation.EventId, followNewest ? readoutId : null);
            }
            else if (ParticipantsPage.IsVisible)
                RefreshParticipantReadouts();
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            StopReadoutSimulation();
            ShowError(error.Message);
        }
    }

    private void StopSimulation(object? sender, RoutedEventArgs e) => StopReadoutSimulation();

    private void StopReadoutSimulation()
    {
        _readoutSimulationTimer.Stop();
        _simulation = null;
        UpdateSimulationControls();
    }

    private async void RollbackSimulation(object? sender, RoutedEventArgs e)
    {
        if (_event is not { } competition)
            return;

        await ShowRegistrationDialog(async () =>
        {
            if (!await new ReadoutRollbackDialog().ShowDialog<bool>(this) || _event?.Id != competition.Id)
                return;

            StopReadoutSimulation();
            _store.RollbackSimulatedReadouts(competition.Id);
            RefreshJournal(competition.Id);
        });
    }

    private void UpdateSimulationControls()
    {
        var running = _simulation.HasValue;
        var simulated = _readouts.Count(readout => readout.SimulationRunId.HasValue);
        StartSimulationButton.IsVisible = !running;
        StartSimulationButton.IsEnabled = _event is not null && _readouts.Count == 0 && !running;
        StopSimulationButton.IsVisible = running;
        RollbackSimulationButton.IsEnabled = simulated > 0;
        SimulationStatus.Text = _simulation is { } active
            ? $"Зчитано {active.Total - active.Pending.Count} з {active.Total}"
            : simulated > 0 ? $"Тестових зчитувань у журналі: {simulated}"
            : _readouts.Count > 0 ? "Запуск доступний для порожнього журналу."
            : "Тестові зчитування з’являтимуться в журналі по одному.";
    }
}
