using System.ComponentModel;
using PunchDesk.Data;

namespace PunchDesk.Views;

internal sealed class ControlCodeMapping(string name, int? existingCode = null) : INotifyPropertyChanged
{
    private string? _codeText = existingCode is { } code ? CourseControl.FormatCode(code) : SuggestCode(name);

    public string Name { get; } = name;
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
