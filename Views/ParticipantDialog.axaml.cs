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
    private readonly IReadOnlyList<Club> _clubs;
    private PendingChipTransfer? _chipTransfer;

    public ParticipantDialog(EventStore store, long eventId, IReadOnlyList<RaceClass> classes, ParticipantRow? participant = null,
        bool isTeamRogaine = false)
    {
        _store = store;
        _eventId = eventId;
        InitializeComponent();
        StartNumberInput.IsVisible = !isTeamRogaine;
        ClassInput.ItemsSource = classes;
        _clubs = store.GetClubs(eventId);
        ClubInput.ItemsSource = _clubs;
        ClubInput.PropertyChanged += (_, change) =>
        {
            if (change.Property == ComboBox.TextProperty)
                UpdateClubHint();
        };
        if (classes.Count == 1)
            ClassInput.SelectedIndex = 0;
        if (participant is not null)
        {
            _participantId = participant.Id;
            Title = ParticipantHeading.Text = "Редагувати учасника";
            SaveParticipantButton.Content = "Зберегти";
            FamilyInput.Text = participant.FamilyName;
            GivenInput.Text = participant.GivenName;
            StartNumberInput.Text = participant.StartNumber;
            ClubInput.SelectedItem = _clubs.FirstOrDefault(club => club.Id == participant.ClubId);
            ChipInput.Text = participant.Chip;
            RentedChipInput.IsChecked = participant.IsChipRented;
            ClassInput.SelectedItem = classes.FirstOrDefault(item => item.Name == participant.ClassName);
        }
        ChipInput.TextChanging += (_, _) =>
        {
            if (_chipTransfer is null)
                return;
            _chipTransfer = null;
            UpdateChipCaptureStatus();
        };
        Opened += (_, _) => FamilyInput.Focus();
    }

    internal ParticipantDialog(EventStore store, long eventId, IReadOnlyList<RaceClass> classes, CardReadout readout, bool isTeamRogaine)
        : this(store, eventId, classes, isTeamRogaine: isTeamRogaine)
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

    internal void AcceptChip(int chip)
    {
        if (!AwaitingChip)
            return;
        SetChipCapture(false);
        try
        {
            var number = chip.ToString(CultureInfo.InvariantCulture);
            var owner = _store.GetParticipants(_eventId).FirstOrDefault(row => row.Id != _participantId && row.Chip == number);
            PendingChipTransfer? transfer = null;
            if (owner is not null)
            {
                var ownerName = $"{owner.FamilyName} {owner.GivenName}";
                if (!_store.HasLatestChipReadout(_eventId, owner.Id, chip))
                    throw new RegistrationException($"Спочатку збережіть зчитку чипа {number} для «{ownerName}».");
                transfer = new PendingChipTransfer(chip, owner.Id, ownerName);
            }
            ChipInput.Text = number;
            _chipTransfer = transfer;
            UpdateChipCaptureStatus();
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            Error.Text = error.Message;
            Error.IsVisible = true;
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
        UpdateChipCaptureStatus();
        if (armed)
            Error.IsVisible = false;
        CaptureChanged?.Invoke();
    }

    private void UpdateChipCaptureStatus()
    {
        if (AwaitingChip)
            ChipCaptureStatus.Text = ChipRecipient.Length == 0 ? "Вставте чип у BSM7-USB."
                : $"Очікуємо чип для учасника «{ChipRecipient}».";
        else if (_chipTransfer is { } transfer)
            ChipCaptureStatus.Text = $"Чип {transfer.Chip} учасника «{transfer.OwnerName}» буде передано після збереження.";
        ChipCaptureStatus.IsVisible = AwaitingChip || _chipTransfer is not null;
        SaveParticipantButton.Content = _participantId.HasValue
            ? (_chipTransfer is null ? "Зберегти" : "Передати чип і зберегти")
            : (_chipTransfer is null ? "Додати" : "Передати чип і додати");
    }

    private Club? FindClub(string name) =>
        _clubs.FirstOrDefault(club => string.Equals(club.Name, name, StringComparison.OrdinalIgnoreCase));

    private void UpdateClubHint()
    {
        var name = ClubInput.Text?.Trim() ?? "";
        NewClubHint.IsVisible = name.Length > 0 && FindClub(name) is null;
        if (NewClubHint.IsVisible)
            NewClubHint.Text = $"Клуб «{name}» буде створено після збереження учасника.";
    }

    private void Save(object? sender, RoutedEventArgs e)
    {
        try
        {
            var clubName = ClubInput.Text?.Trim() ?? "";
            var row = new ParticipantRow
            {
                Id = _participantId ?? 0,
                FamilyName = FamilyInput.Text ?? "", GivenName = GivenInput.Text ?? "",
                StartNumber = StartNumberInput.IsVisible ? StartNumberInput.Text : null,
                ClassName = (ClassInput.SelectedItem as RaceClass)?.Name ?? "",
                Club = clubName, ClubId = FindClub(clubName)?.Id, Chip = ChipInput.Text ?? "",
                IsChipRented = RentedChipInput.IsChecked == true,
            };
            if (_readoutId is { } readoutId)
                _store.AddParticipantForReadout(_eventId, readoutId, row);
            else if (_chipTransfer is { } transfer && EventStore.ParseChip(row.Chip) == transfer.Chip)
                _store.SaveParticipantWithChipTransfer(_eventId, row, transfer.OwnerId);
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

    private sealed record PendingChipTransfer(int Chip, long OwnerId, string OwnerName);
}
