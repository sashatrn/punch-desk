using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class ParticipantDialog : Window
{
    private readonly EventStore _store;
    private readonly long _eventId;
    private readonly long? _participantId;
    private readonly long? _readoutId;

    public ParticipantDialog(EventStore store, long eventId, IReadOnlyList<RaceClass> classes, ParticipantRow? participant = null)
    {
        _store = store;
        _eventId = eventId;
        InitializeComponent();
        ClassInput.ItemsSource = classes;
        if (classes.Count == 1)
            ClassInput.SelectedIndex = 0;
        if (participant is not null)
        {
            _participantId = participant.Id;
            Title = ParticipantHeading.Text = "Редагувати учасника";
            SaveParticipantButton.Content = "Зберегти";
            FamilyInput.Text = participant.FamilyName;
            GivenInput.Text = participant.GivenName;
            ClubInput.Text = participant.Club;
            ChipInput.Text = participant.Chip;
            RentedChipInput.IsChecked = participant.IsChipRented;
            ClassInput.SelectedItem = classes.FirstOrDefault(item => item.Name == participant.ClassName);
        }
        Opened += (_, _) => FamilyInput.Focus();
    }

    internal ParticipantDialog(EventStore store, long eventId, IReadOnlyList<RaceClass> classes, CardReadout readout)
        : this(store, eventId, classes)
    {
        _readoutId = readout.Id;
        ChipInput.Text = readout.Chip.ToString(CultureInfo.InvariantCulture);
        ChipInput.IsReadOnly = true;
        ScanChipButton.IsVisible = false;
        SaveParticipantButton.Content = "Додати й прив’язати";
    }

    internal bool AwaitingChip { get; private set; }
    internal string ChipRecipient => $"{FamilyInput.Text} {GivenInput.Text}".Trim();
    internal event Action? CaptureChanged;

    internal void SetChipReaderAvailable(bool available)
    {
        ScanChipButton.IsEnabled = available;
        if (!available && AwaitingChip)
            SetChipCapture(false);
    }

    internal bool AcceptChip(int chip)
    {
        if (!AwaitingChip)
            return false;
        SetChipCapture(false);
        try
        {
            var number = chip.ToString(CultureInfo.InvariantCulture);
            var owner = _store.GetParticipants(_eventId).FirstOrDefault(row => row.Id != _participantId && row.Chip == number);
            if (owner is not null)
                throw new RegistrationException($"Чип {number} уже прив’язано до учасника «{owner.FamilyName} {owner.GivenName}».");
            ChipInput.Text = number;
            return true;
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            Error.Text = error.Message;
            Error.IsVisible = true;
            return false;
        }
    }

    private void ToggleChipCapture(object? sender, RoutedEventArgs e)
    {
        if (ScanChipButton.IsEnabled)
            SetChipCapture(!AwaitingChip);
    }

    private void SetChipCapture(bool armed)
    {
        AwaitingChip = armed;
        ScanChipButton.Content = armed ? "Скасувати зчитку" : "Зчитати номер чипа";
        ChipCaptureStatus.Text = ChipRecipient.Length == 0 ? "Вставте чип у BSM7-USB."
            : $"Очікуємо чип для учасника «{ChipRecipient}».";
        ChipCaptureStatus.IsVisible = armed;
        if (armed)
            Error.IsVisible = false;
        CaptureChanged?.Invoke();
    }

    private void Save(object? sender, RoutedEventArgs e)
    {
        try
        {
            var row = new ParticipantRow
            {
                Id = _participantId ?? 0,
                FamilyName = FamilyInput.Text ?? "", GivenName = GivenInput.Text ?? "",
                ClassName = (ClassInput.SelectedItem as RaceClass)?.Name ?? "",
                Club = ClubInput.Text ?? "", Chip = ChipInput.Text ?? "",
                IsChipRented = RentedChipInput.IsChecked == true,
            };
            if (_readoutId is { } readoutId)
                _store.AddParticipantForReadout(_eventId, readoutId, row);
            else if (_participantId.HasValue)
                _store.UpdateParticipant(_eventId, row);
            else
                _store.AddParticipants(_eventId, [row]);
            Close(true);
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            Error.Text = error.Message;
            Error.IsVisible = true;
        }
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close(false);
}
