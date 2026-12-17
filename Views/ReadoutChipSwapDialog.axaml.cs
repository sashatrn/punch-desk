using Avalonia.Controls;
using Avalonia.Interactivity;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class ReadoutChipSwapDialog : Window
{
    internal ReadoutChipSwapDialog(ParticipantRow firstOwner, CardReadout first, ParticipantRow other,
        IReadOnlyList<CardReadout> otherReadouts)
    {
        InitializeComponent();
        var firstName = $"{firstOwner.FamilyName} {firstOwner.GivenName}";
        var otherName = $"{other.FamilyName} {other.GivenName}";
        SwapSummary.Text = $"{firstName} · {first.Chip} → {other.Chip}\n{otherName} · {other.Chip} → {first.Chip}";
        FirstReadoutSummary.Text = $"{DescribeReadout(first)} → {otherName}";
        OtherReadoutPicker.IsVisible = otherReadouts.Count > 0;
        OtherReadoutSummary.Text = otherReadouts.Count == 0
            ? $"Зчиток чипа {other.Chip} для «{otherName}» ще немає."
            : $"Вибрана зчитка чипа {other.Chip} перейде до учасника «{firstName}».";
        OtherReadoutPicker.ItemsSource = otherReadouts.Select(readout => new ChipSwapReadoutOption(readout.Id, DescribeReadout(readout)))
            .Append(new ChipSwapReadoutOption(null, "Перенести лише першу зчитку")).ToArray();
        OtherReadoutPicker.SelectedIndex = otherReadouts.Count == 1 ? 0 : -1;
        UpdateConfirmation();
    }

    internal long? OtherReadoutId => (OtherReadoutPicker.SelectedItem as ChipSwapReadoutOption)?.Id;

    private static string DescribeReadout(CardReadout readout) => $"{new ReadoutListRow(readout).HistoryLabel} · КП {readout.PunchCount}";

    private void OtherReadoutSelected(object? sender, SelectionChangedEventArgs e) => UpdateConfirmation();

    private void UpdateConfirmation() =>
        ConfirmSwapButton.IsEnabled = !OtherReadoutPicker.IsVisible || OtherReadoutPicker.SelectedItem is not null;

    private void Confirm(object? sender, RoutedEventArgs e)
    {
        if (ConfirmSwapButton.IsEnabled)
            Close(true);
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close(false);
}

internal sealed record ChipSwapReadoutOption(long? Id, string Label);
