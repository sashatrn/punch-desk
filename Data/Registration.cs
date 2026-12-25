using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace PunchDesk.Data;

internal enum CompetitionFormat { Classic, Rogaine, TeamRogaine, Relay }

public sealed record Competition(long Id, string Name, DateOnly Date)
{
    public bool IsTest { get; init; }
    public ResultScoring Scoring { get; init; }
    public TeamScoring TeamScoring { get; init; }
    internal AppliedScoringRules? Rules { get; init; }
    internal RogaineRules? Rogaine { get; init; }
    internal bool IsTeamRogaine { get; init; }
    internal bool IsRelay { get; init; }
    internal bool HasTeams => IsTeamRogaine || IsRelay;
    public string DisplayName => IsTest ? $"{Name} (тестове)" : Name;
    public string DisplayDate => Date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
}

public sealed record Course(long Id, string Name, string Controls)
{
    internal string? ControlNames { get; init; }
    public double? LengthMeters { get; init; }
    internal int? TimeLimitMinutes { get; init; }
    public string DisplayName => FormatDisplayName(Name, LengthMeters);

    internal static string FormatDisplayName(string name, double? lengthMeters) => lengthMeters is { } length
        ? $"{name} · {FormatLength(length)}" : name;

    internal static string FormatLength(double meters) => $"{(meters / 1000).ToString("0.###", CultureInfo.GetCultureInfo("uk-UA"))} км";

    private string[] GetControlNames() => ControlNames is null
        ? Controls.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        : JsonSerializer.Deserialize<string[]>(ControlNames)!;

    internal int[] GetControlCodes() => Controls.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Select(code => int.Parse(code, CultureInfo.InvariantCulture)).ToArray();

    internal CourseControl[] GetControls() => GetControlNames().Zip(GetControlCodes(), (name, code) => new CourseControl(name, code)).ToArray();
}

internal sealed record CourseTimeLimit(int? LimitMinutes)
{
    internal const int MaxMinutes = 10080;

    internal static string FormatHours(int minutes) => FormattableString.Invariant($"{minutes / 60}:{minutes % 60:00}");

    internal static bool TryParseHours(string? value, out int result)
    {
        result = 0;
        var parts = (value ?? "").Trim().Split(':');
        if (parts.Length > 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var hours)
            || hours > MaxMinutes / 60)
            return false;

        var minutes = 0;
        if (parts.Length == 2 && (parts[1].Length != 2
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out minutes) || minutes >= 60))
            return false;

        var total = hours * 60 + minutes;
        if (total is < 1 or > MaxMinutes)
            return false;
        result = total;
        return true;
    }

    internal static string InputError => $"Введіть ліміт часу у форматі год:хв від 0:01 до {FormatHours(MaxMinutes)}.";
}

public sealed record RaceClass(long Id, string Name, long CourseId, string CourseName)
{
    public TeamCategory TeamCategory { get; init; }
}

public sealed class ParticipantRow : INotifyPropertyChanged
{
    private string _error = "";
    private string _teamImportStatus = "";
    private string? _club = "";
    private bool _isChipRented = true;

    public long Id { get; init; }
    public string? FamilyName { get; set; } = "";
    public string? GivenName { get; set; } = "";
    public string? ClassName { get; set; } = "";
    internal long? ClubId { get; set; }
    public string? Club
    {
        get => _club;
        set
        {
            if (_club == value)
                return;

            _club = value;
            ClubId = null;
        }
    }
    public string? Chip { get; set; } = "";
    public string? StartNumber { get; set; } = "";
    public string? TeamName { get; init; }
    public int? TeamNumber { get; init; }
    public int? RelayLeg { get; init; }
    public string? TeamLabel => TeamNumber is int number ? $"№ {number} · {TeamName}" : null;
    internal string? TeamClassName { get; init; }
    public string? ClipboardClassName => TeamClassName ?? ClassName;
    public string? ImportTeamName { get; set; }
    public string? ImportTeamNumber { get; set; }
    public string? ImportRelayLeg { get; set; }
    public string TeamImportStatus
    {
        get => _teamImportStatus;
        internal set
        {
            if (_teamImportStatus == value)
                return;

            _teamImportStatus = value;
            NotifyPropertyChanged();
        }
    }

    public bool IsChipRented
    {
        get => _isChipRented;
        set
        {
            InvalidRentalValue = false;
            if (_isChipRented == value)
                return;

            _isChipRented = value;
            NotifyPropertyChanged();
            NotifyPropertyChanged(nameof(RentalClipboardValue));
        }
    }

    internal bool InvalidRentalValue { get; set; }
    public string RentalClipboardValue => IsChipRented ? "1" : "0";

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
