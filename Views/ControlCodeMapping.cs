using System.ComponentModel;
using PunchDesk.Data;

namespace PunchDesk.Views;

internal sealed class ControlCodeMapping(string name) : INotifyPropertyChanged
{
    private string? _codeText;

    public string Name { get; } = name;
    public string? Suggestion { get; } = SuggestCode(name);
    public int? Code => CourseControl.ParseCode(CodeText);

    public string? CodeText
    {
        get => _codeText;
        set
        {
            if (_codeText == value)
                return;
            _codeText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CodeText)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private static string? SuggestCode(string name)
    {
        var digits = new string(name.TakeWhile(char.IsAsciiDigit).ToArray());
        return digits.Length < name.Length && name.Skip(digits.Length).All(char.IsLetter)
            && CourseControl.ParseCode(digits) is { } code ? CourseControl.FormatCode(code) : null;
    }
}
