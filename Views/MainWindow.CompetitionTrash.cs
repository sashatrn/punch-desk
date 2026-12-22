using Avalonia.Interactivity;

namespace PunchDesk.Views;

public partial class MainWindow
{
    private async void TrashCompetition(object? sender, RoutedEventArgs e) => await TrashCurrentCompetition();

    private Task TrashCurrentCompetition() => ShowRegistrationDialog(async () =>
    {
        if (_event is not { } competition)
            return;

        var confirmation = new ReadoutConfirmationDialog("Видалити змагання",
            $"Перемістити «{competition.DisplayName}» від {competition.DisplayDate} у кошик?\n\nЗмагання закриється разом із живим табло. Відновити його можна з меню «Змагання».",
            "Перемістити в кошик");
        if (!await confirmation.ShowDialog<bool>(this) || _event?.Id != competition.Id)
            return;

        _store.SetCompetitionTrashed(competition.Id, trashed: true);
        CloseCurrentCompetition();
    });

    private async void OpenCompetitionTrash(object? sender, RoutedEventArgs e) => await ShowCompetitionTrash();

    private Task ShowCompetitionTrash() => ShowRegistrationDialog(async () =>
    {
        await new CompetitionTrashDialog(_store).ShowDialog(this);
        RefreshCompetitionMenu();
    });
}
