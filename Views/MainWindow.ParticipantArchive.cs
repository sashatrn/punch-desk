using Avalonia.Controls;
using Avalonia.Interactivity;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class MainWindow
{
    private async void DeleteParticipant(object? sender, RoutedEventArgs e) => await ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition || !ParticipantsGrid.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true)
            || ParticipantsGrid.SelectedItem is not ParticipantRow participant)
            return;

        var preview = _store.GetParticipantRemoval(competition.Id, participant.Id);
        var action = preview.ReadoutCount == 0 ? "Видалити" : "Перенести в архів";
        var consequence = preview.ReadoutCount == 0
            ? (preview.HasStart ? "Призначений стартовий час також буде видалено." : "Учасника буде видалено зі змагання.")
            : $"Учасник зникне зі стартового протоколу й результатів. Стартовий час і зчитки ({preview.ReadoutCount}) збережуться.";
        var release = preview.Chip is int chip ? $" Чип {chip} стане вільним." : "";
        var confirmation = new ReadoutConfirmationDialog("Видалити учасника",
            $"{action} учасника «{preview.Name}»?\n\n{consequence}{release}", action);
        if (!await confirmation.ShowDialog<bool>(this) || _event?.Id != competition.Id)
            return;

        _store.RemoveParticipant(competition.Id, preview);
        RefreshAfterParticipantArchive(competition.Id);
    });

    private async void DeleteAllParticipants(object? sender, RoutedEventArgs e) => await ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition || !ParticipantsGrid.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true))
            return;

        var preview = _store.GetParticipantListRemoval(competition.Id);
        var archived = preview.ArchivedCount > 0 ? $" З них в архіві — {preview.ArchivedCount}." : "";
        var teamConsequences = competition.HasTeams ? " Команди й спільні стартові часи також буде видалено." : "";
        var confirmation = new ReadoutConfirmationDialog("Видалити всіх учасників",
            $"Назавжди видалити всіх учасників змагання? Усього — {preview.Count}.{archived}\n\n"
            + $"Чипи звільняться, а призначені стартові часи буде видалено.{teamConsequences}\n"
            + "Групи, дистанції, КП та клуби збережуться.", "Видалити всіх");
        if (!await confirmation.ShowDialog<bool>(this) || _event?.Id != competition.Id)
            return;

        _store.RemoveAllParticipants(competition.Id, preview);
        _excludedFromStage.Clear();
        EndReadoutSimulation();
        ResetStartProtocol();
        RefreshAfterParticipantArchive(competition.Id);
        ParticipantSearch.Clear();
        WithoutChip.IsChecked = false;
    });

    private async void OpenParticipantArchive(object? sender, RoutedEventArgs e) => await ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition || !ParticipantsGrid.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true))
            return;

        var archive = new ParticipantArchiveDialog(_store, competition.Id);
        await archive.ShowDialog(this);
        if (archive.LastRestoredId is long participantId && _event?.Id == competition.Id)
            RefreshAfterParticipantArchive(competition.Id, participantId);
    });

    private void RefreshAfterParticipantArchive(long eventId, long? participantId = null)
    {
        ResetSiTarget();
        RefreshParticipants(eventId, participantId);
        RefreshJournal(eventId);
    }
}
