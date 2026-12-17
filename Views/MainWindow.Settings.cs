using Avalonia.Interactivity;
using PunchDesk.Data;

namespace PunchDesk.Views;

public partial class MainWindow
{
    private ReaderPreferences _readerPreferences = new();
    private bool _applyingSoundSettings;
    private bool _testingRentalPrompt;

    private void InitializeReaderPreferences()
    {
        _readerPreferences = _store.GetReaderPreferences();
        ApplySoundSettings();
        RentalPromptEnabled.IsCheckedChanged += (_, _) => SaveSoundSettings();
        RentalPromptVolume.ValueChanged += (_, _) => SaveSoundSettings();
    }

    private async void ShowSettings(object? sender, RoutedEventArgs e)
    {
        ShowSection(Section.Settings);
        LoadSiPorts();
        await LoadReceiptPrinters();
    }

    private bool SaveReaderPreferences(ReaderPreferences preferences)
    {
        if (preferences == _readerPreferences)
            return true;
        if (!Run(() => _store.SaveReaderPreferences(preferences)))
            return false;

        _readerPreferences = preferences;
        return true;
    }

    private void ApplySoundSettings()
    {
        _applyingSoundSettings = true;
        RentalPromptEnabled.IsChecked = _readerPreferences.RentalPromptEnabled;
        RentalPromptVolume.Value = _readerPreferences.RentalPromptVolume;
        _applyingSoundSettings = false;
        UpdateSoundSettings();
    }

    private void SaveSoundSettings()
    {
        if (_applyingSoundSettings)
            return;

        if (!SaveReaderPreferences(_readerPreferences with
        {
            RentalPromptEnabled = RentalPromptEnabled.IsChecked == true,
            RentalPromptVolume = (int)Math.Round(RentalPromptVolume.Value)
        }))
            ApplySoundSettings();
        else
            UpdateSoundSettings();
    }

    private void UpdateSoundSettings()
    {
        RentalPromptVolumeLabel.Text = $"{_readerPreferences.RentalPromptVolume}%";
        TestRentalPromptButton.IsEnabled = !_testingRentalPrompt && _readerPreferences.RentalPromptVolume > 0;
    }

    private async void TestRentalPrompt(object? sender, RoutedEventArgs e)
    {
        if (_testingRentalPrompt || _readerPreferences.RentalPromptVolume == 0)
            return;

        _testingRentalPrompt = true;
        UpdateSoundSettings();
        ShowError(null);
        try
        {
            if (!await _playRentedChipPrompt(_readerPreferences.RentalPromptVolume))
                ShowError("Не вдалося відтворити звук. Перевірте пристрій виводу звуку.");
        }
        finally
        {
            _testingRentalPrompt = false;
            UpdateSoundSettings();
        }
    }
}
