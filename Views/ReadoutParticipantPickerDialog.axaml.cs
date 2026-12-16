using Avalonia.Controls;
using Avalonia.Interactivity;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class ReadoutParticipantPickerDialog : Window
{
    private readonly IReadOnlyList<ParticipantRow> _participants;
    private readonly int _chip;

    internal ReadoutParticipantPickerDialog(IReadOnlyList<ParticipantRow> participants, int chip)
    {
        _participants = participants.OrderBy(row => row.FamilyName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(row => row.GivenName, StringComparer.CurrentCultureIgnoreCase).ToArray();
        _chip = chip;
        InitializeComponent();
        ChipHeading.Text = $"Власник чипа {chip}";
        PickerSearch.TextChanged += (_, _) => ApplyFilter();
        ParticipantPicker.SelectionChanged += (_, _) => UpdateConfirmation();
        Opened += (_, _) => PickerSearch.Focus();
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var query = PickerSearch.Text?.Trim() ?? "";
        var selected = ParticipantPicker.SelectedItem as ParticipantRow;
        var rows = _participants.Where(row => query.Length == 0
            || $"{row.FamilyName} {row.GivenName}".Contains(query, StringComparison.OrdinalIgnoreCase)
            || row.Club?.Contains(query, StringComparison.OrdinalIgnoreCase) == true
            || row.Chip?.Contains(query, StringComparison.Ordinal) == true).ToArray();
        ParticipantPicker.ItemsSource = rows;
        ParticipantPicker.SelectedItem = rows.FirstOrDefault(row => row.Id == selected?.Id);
        PickerEmpty.IsVisible = rows.Length == 0;
        UpdateConfirmation();
    }

    private void UpdateConfirmation()
    {
        var selected = ParticipantPicker.SelectedItem as ParticipantRow;
        var previousChip = EventStore.ParseChip(selected?.Chip);
        var replacing = previousChip.HasValue && previousChip != _chip;
        ReplacementHint.IsVisible = replacing;
        ReplacementHint.Text = replacing ? $"Замінити чип {previousChip} на {_chip} для «{selected!.FamilyName} {selected.GivenName}»?" : "";
        ConfirmLinkButton.Content = replacing ? "Замінити чип і прив’язати" : "Прив’язати зчитування";
        ConfirmLinkButton.IsEnabled = selected is not null;
    }

    private void Confirm(object? sender, RoutedEventArgs e)
    {
        if (ParticipantPicker.SelectedItem is ParticipantRow participant)
            Close(participant);
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close();
}
