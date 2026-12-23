using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;
using PunchDesk.SportIdent;

namespace PunchDesk.Views;

public partial class MainWindow
{
    private static readonly IBrush ReadoutBackground = new SolidColorBrush(Color.Parse("#E7F3EB"));
    private static readonly IBrush AssignmentBackground = new SolidColorBrush(Color.Parse("#FFF0D0"));

    private readonly Func<string, ISiTransport> _openSiPort;
    private readonly Func<string[]> _getSiPorts;
    private readonly Func<int, Task<bool>> _playRentedChipPrompt;
    private CancellationTokenSource? _readerStop;
    private bool _readerConnected;
    private bool _loadingSiPorts;
    private long _readerTargetVersion;
    private ParticipantDialog? _siParticipantDialog;
    private PendingChip? _pendingChip;

    private bool IsChipAssignment => ReaderMode.SelectedIndex == 1;

    private void InitializeSiReader()
    {
        ReaderMode.SelectedIndex = 0;
        ReaderMode.SelectionChanged += (_, _) =>
        {
            ResetSiTarget();
            _siParticipantDialog?.SetChipReaderAvailable(_readerConnected && !IsChipAssignment);
        };
        ReaderPort.SelectionChanged += (_, _) =>
        {
            if (_loadingSiPorts)
                return;
            if (ReaderPort.SelectedItem is string port && !SaveReaderPreferences(_readerPreferences with { PortName = port }))
                LoadSiPorts();
            else
                UpdateSiStrip();
        };
        Closed += (_, _) => _readerStop?.Cancel();
        LoadSiPorts();
        UpdateSiStrip();
    }

    private void RefreshSiPorts(object? sender, RoutedEventArgs e) => LoadSiPorts();

    private void LoadSiPorts()
    {
        if (_readerStop is not null)
            return;
        _loadingSiPorts = true;
        try
        {
            var ports = _getSiPorts();
            ReaderPort.ItemsSource = ports;
            ReaderPort.SelectedItem = ports.FirstOrDefault(port => port == _readerPreferences.PortName);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            ShowSiFeedback($"Не вдалося знайти порти SPORTident. {error.Message}", error: true);
        }
        finally
        {
            _loadingSiPorts = false;
            UpdateSiStrip();
        }
    }

    private async void ToggleSiReader(object? sender, RoutedEventArgs e)
    {
        if (_readerStop is { } active)
        {
            active.Cancel();
            ResetSiTarget();
            ReaderConnection.Text = "Від’єднання BSM7-USB…";
            return;
        }
        if (ReaderPort.SelectedItem is not string portName)
            return;

        using var stop = new CancellationTokenSource();
        _readerStop = stop;
        ReaderConnection.Text = "Підключення BSM7-USB…";
        ShowSiFeedback(null);
        UpdateSiStrip();
        try
        {
            await Task.Run(async () =>
            {
                using var port = _openSiPort(portName);
                await new SiReader(port).RunAsync(
                    async firmware => await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (stop.IsCancellationRequested)
                            return;
                        _readerConnected = true;
                        ReaderConnection.Text = $"BSM7-USB підключена · {firmware}";
                        _siParticipantDialog?.SetChipReaderAvailable(!IsChipAssignment);
                        UpdateSiStrip();
                    }),
                    async chip => await Dispatcher.UIThread.InvokeAsync(() =>
                        stop.IsCancellationRequested ? null : RouteSiChip(chip, stop.Token)),
                    async message => await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (!stop.IsCancellationRequested)
                            ShowSiFeedback(message, error: true);
                    }),
                    stop.Token);
            });
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or SiProtocolException or TimeoutException or PlatformNotSupportedException or ArgumentException)
        {
            if (!stop.IsCancellationRequested)
                ShowSiFeedback($"Не вдалося прочитати BSM7-USB. {error.Message}", error: true);
        }
        finally
        {
            _readerConnected = false;
            _readerStop = null;
            _siParticipantDialog?.SetChipReaderAvailable(false);
            ResetSiTarget();
            ReaderConnection.Text = "BSM7-USB від’єднана";
        }
    }

    private SiScanRequest? RouteSiChip(int chip, CancellationToken token)
    {
        if (_event is not { } competition)
        {
            ShowSiFeedback("Відкрийте змагання для зчитування.", error: true);
            return null;
        }

        var version = _readerTargetVersion;
        var stageStore = _store;
        var report = StageReport(competition);
        if (_siParticipantDialog is { AwaitingChip: true } dialog)
            return Request(fullReadout: false, _ =>
            {
                if (ReferenceEquals(_siParticipantDialog, dialog))
                    dialog.AcceptChip(chip);
            });

        if (IsChipAssignment)
        {
            if (_dialogOpen || !ParticipantsPage.IsVisible || ParticipantsGrid.SelectedItem is not ParticipantRow participant)
            {
                ShowSiFeedback("Виберіть учасника в таблиці й вставте чип знову.", error: true);
                return null;
            }
            if (_pendingChip is not null)
                return null;

            return Request(fullReadout: false, _ => ReceiveAssignedChip(competition.Id, participant.Id, chip));
        }

        return Request(fullReadout: true, result =>
        {
            if (result is null)
                return;
            var (id, isChipRented, participantId) = stageStore.RecordReadout(competition.Id, result);
            if (participantId is long registered)
                QueueAutomaticReceipt(stageStore, report, id, registered, result.Chip);
            if (isChipRented && _readerPreferences is { RentalPromptEnabled: true, RentalPromptVolume: > 0 } settings)
                _ = _playRentedChipPrompt(settings.RentalPromptVolume);
            try
            {
                if (ReferenceEquals(stageStore, _store))
                {
                    RefreshJournal(competition.Id, id);
                    if (ParticipantsPage.IsVisible)
                        RefreshParticipantReadouts();
                    ShowSiFeedback($"Зчитано чип {chip} · КП {result.Punches.Count}");
                }
                else
                    ShowSiFeedback($"Зчитку чипа {chip} збережено для «{report.DisplayName}».");
            }
            catch (SqliteException error)
            {
                ShowSiFeedback($"Зчитку чипа {chip} збережено. Не вдалося оновити журнал. {error.Message}", error: true);
            }
        });

        SiScanRequest Request(bool fullReadout, Action<CardReadoutInput?> apply) =>
            new(fullReadout, async result => await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested || _event?.Id != competition.Id ||
                    (version != _readerTargetVersion && (!fullReadout || ReferenceEquals(stageStore, _store))))
                {
                    if (!token.IsCancellationRequested)
                        ShowSiFeedback("Призначення зчитки змінилося. Вставте чип знову.", error: true);
                    return;
                }

                try
                {
                    apply(result);
                }
                catch (Exception error) when (error is RegistrationException or SqliteException)
                {
                    ShowSiFeedback(error.Message, error: true);
                }
            }));
    }

    private void ReceiveAssignedChip(long eventId, long participantId, int chip)
    {
        var participants = _store.GetParticipants(eventId);
        var participant = participants.FirstOrDefault(row => row.Id == participantId)
            ?? throw new RegistrationException("Вибраного учасника вже немає у змаганні.");
        var owner = participants.FirstOrDefault(row => row.Id != participantId && EventStore.ParseChip(row.Chip) == chip);
        if (owner is not null && !_store.HasLatestChipReadout(eventId, owner.Id, chip))
            throw new RegistrationException($"Спочатку збережіть зчитку чипа {chip} для «{ParticipantName(owner)}».");

        var old = EventStore.ParseChip(participant.Chip);
        if (old == chip)
        {
            ShowSiFeedback($"Чип {chip} уже прив’язано до «{ParticipantName(participant)}».");
            return;
        }

        var assignment = new PendingChip(eventId, participantId, ParticipantName(participant), old, chip, owner?.Id);
        if (owner is null && old is null)
        {
            SaveSiAssignment(assignment);
            return;
        }

        _pendingChip = assignment;
        if (owner is not null)
        {
            var question = $"Передати чип {chip} від «{ParticipantName(owner)}» до «{assignment.Name}»?";
            if (old is not null)
                question += $" Він замінить чип {old}.";
            ShowSiFeedback(question);
        }
        else
            ShowSiFeedback($"Замінити чип {old} на {chip} для «{assignment.Name}»?");
        UpdateSiStrip();
    }

    private void SaveSiAssignment(PendingChip assignment)
    {
        _store.AssignScannedChip(assignment.EventId, assignment.ParticipantId, assignment.Previous, assignment.Chip,
            assignment.ConfirmedOwnerId);
        try
        {
            RefreshParticipants(assignment.EventId, assignment.ParticipantId);
            ShowSiFeedback($"Чип {assignment.Chip} прив’язано до «{assignment.Name}».");
        }
        catch (SqliteException error)
        {
            ShowSiFeedback($"Чип {assignment.Chip} прив’язано. Не вдалося оновити таблицю. {error.Message}", error: true);
        }
    }

    private void ReplaceScannedChip(object? sender, RoutedEventArgs e)
    {
        if (_pendingChip is not { } assignment)
            return;
        _pendingChip = null;
        UpdateSiStrip();
        try
        {
            SaveSiAssignment(assignment);
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            ShowSiFeedback(error.Message, error: true);
        }
    }

    private void CancelScannedChip(object? sender, RoutedEventArgs e) => ResetSiTarget();

    private void ResetSiTarget()
    {
        _readerTargetVersion++;
        if (_pendingChip is not null)
        {
            _pendingChip = null;
            ShowSiFeedback(null);
        }
        UpdateSiStrip();
    }

    private void UpdateSiStrip()
    {
        ReaderStrip.Background = IsChipAssignment || _siParticipantDialog?.AwaitingChip == true
            ? AssignmentBackground : ReadoutBackground;

        ReaderDestination.Text = _siParticipantDialog is { AwaitingChip: true } dialog
            ? (dialog.ChipRecipient.Length == 0 ? "Разова зчитка номера" : $"Разова зчитка · {dialog.ChipRecipient}")
            : _event is null ? "Відкрийте змагання"
            : IsChipAssignment ? (ParticipantsPage.IsVisible && ParticipantsGrid.SelectedItem is ParticipantRow participant
                ? $"Учасник · {ParticipantName(participant)}" : "Виберіть учасника в таблиці")
            : "Старт, фініш і КП → журнал";

        if (_readerStop is null)
            ReaderConnection.Text = "BSM7-USB від’єднана";
        ReaderConnectionButton.Content = _readerStop is null ? "Підключити" : "Від’єднати";
        ReaderConnectionButton.IsEnabled = _readerStop is { } stop ? !stop.IsCancellationRequested : ReaderPort.SelectedItem is string;
        ReaderPort.IsEnabled = RefreshReaderPorts.IsEnabled = _readerStop is null;
        UnavailableReaderPort.IsVisible = ReaderPort.SelectedItem is null && _readerPreferences.PortName is not null;
        UnavailableReaderPort.Text = UnavailableReaderPort.IsVisible
            ? $"Збережений порт {_readerPreferences.PortName} зараз недоступний." : null;
        ConfirmChipReplacement.IsVisible = CancelChipReplacement.IsVisible = _pendingChip is not null;
        ConfirmChipReplacement.Content = _pendingChip?.ConfirmedOwnerId is not null ? "Передати чип" : "Замінити чип";
        EditParticipantButton.IsEnabled = DeleteParticipantButton.IsEnabled = ParticipantsGrid.SelectedItem is ParticipantRow;
    }

    private void ShowSiFeedback(string? message, bool error = false)
    {
        ReaderFeedback.Classes.Set("error", error);
        ReaderFeedback.Text = message;
        ReaderFeedback.IsVisible = message is not null;
    }

    private sealed record PendingChip(long EventId, long ParticipantId, string Name, int? Previous, int Chip,
        long? ConfirmedOwnerId);
}
