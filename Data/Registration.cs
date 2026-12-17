using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace PunchDesk.Data;

public sealed record Competition(long Id, string Name, DateOnly Date)
{
    public bool IsTest { get; init; }
    public ResultScoring Scoring { get; init; }
    public string DisplayName => IsTest ? $"{Name} (тестове)" : Name;
    public string DisplayDate => Date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
}

public sealed record Course(long Id, string Name, string Controls)
{
    internal string? ControlNames { get; init; }

    public string DisplayControls => ControlNames is null ? Controls : string.Join(' ', GetControlNames());

    internal string[] GetControlNames() => ControlNames is null
        ? Controls.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        : JsonSerializer.Deserialize<string[]>(ControlNames)!;

    internal int[] GetControlCodes() => Controls.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Select(code => int.Parse(code, CultureInfo.InvariantCulture)).ToArray();

    internal CourseControl[] GetControls() => GetControlNames().Zip(GetControlCodes(), (name, code) => new CourseControl(name, code)).ToArray();
}

public sealed record RaceClass(long Id, string Name, long CourseId, string CourseName);

public sealed class ParticipantRow : INotifyPropertyChanged
{
    private string _error = "";
    private bool _isChipRented = true;

    public long Id { get; init; }
    public string? FamilyName { get; set; } = "";
    public string? GivenName { get; set; } = "";
    public string? ClassName { get; set; } = "";
    public string? Club { get; set; } = "";
    public string? Chip { get; set; } = "";
    public bool IsChipRented
    {
        get => _isChipRented;
        set
        {
            if (_isChipRented == value)
                return;

            _isChipRented = value;
            NotifyPropertyChanged();
        }
    }

    public string Error
    {
        get => _error;
        set
        {
            if (_error == value)
                return;

            _error = value;
            NotifyPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void NotifyPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class RegistrationException(string message) : Exception(message);
