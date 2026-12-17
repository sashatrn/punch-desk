using System.ComponentModel;
using System.Runtime.CompilerServices;
using PunchDesk.Data;

namespace PunchDesk.Views;

internal enum CourseImportAction { Add, Rename, Replace }

internal sealed record CourseImportOption(CourseImportAction Action, string Label);

internal sealed class CourseImportRow : INotifyPropertyChanged
{
    private static readonly CourseImportOption Add = new(CourseImportAction.Add, "Додати");
    private static readonly CourseImportOption Rename = new(CourseImportAction.Rename, "Додати під іншою назвою");
    private static readonly CourseImportOption Replace = new(CourseImportAction.Replace, "Замінити наявну");

    private readonly CourseImportTarget? _target;
    private CourseImportOption? _choice;
    private bool _isSelected;
    private bool _canSelectGroup;

    public CourseImportRow(IofCourse course, CourseImportTarget? target, bool repeatedName, bool hasNamesakeGroup,
        string suggestedName)
    {
        Course = course;
        _target = target;
        NewName = suggestedName;
        if (course.Issue is not null)
        {
            Detail = course.Issue;
            Options = [];
        }
        else if (target is not null && MatchesCourse(target.Course, course))
        {
            Detail = "Така дистанція з цими КП уже є у змаганні.";
            Options = [];
            MatchingCourse = hasNamesakeGroup ? null : target.Course;
            _isSelected = MatchingCourse is not null;
        }
        else if (target is not null)
        {
            Detail = $"Наявна дистанція має інші КП: {target.Course.DisplayControls}";
            Options = [Rename, Replace];
        }
        else
        {
            Detail = repeatedName ? "У файлі є ще одна дистанція з цією назвою." : "";
            Options = [Add, Rename];
            if (!repeatedName)
            {
                _choice = Add;
                _isSelected = true;
            }
        }
    }

    public IofCourse Course { get; }
    public string DisplayName => Course.Race is { } race ? $"{Course.Name} · етап {race}" : Course.Name;
    public string ImportedControls => $"КП з файлу: {Course.Controls}";
    public bool HasControls => Course.ControlNames.Count > 0;
    public IReadOnlyList<CourseImportOption> Options { get; }
    public string Detail { get; }
    public bool HasDetail => Detail.Length > 0;
    public bool CanChoose => Options.Count > 0;
    public bool CanSelect => CanChoose || _canSelectGroup;
    public string NewName { get; set; }
    public bool IsRenaming => Choice?.Action == CourseImportAction.Rename;
    public bool IsReplacing => IsSelected && Choice?.Action == CourseImportAction.Replace;
    public bool WarnAboutReadouts => IsReplacing && _target?.HasReadouts == true;
    public Course? MatchingCourse { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
                return;
            _isSelected = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(WarnAboutReadouts));
        }
    }

    public CourseImportOption? Choice
    {
        get => _choice;
        set
        {
            if (_choice == value)
                return;
            _choice = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsRenaming));
            OnPropertyChanged(nameof(WarnAboutReadouts));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private static bool MatchesCourse(Course existing, IofCourse imported)
    {
        var controls = existing.GetControls();
        return controls.Length == imported.ControlNames.Count && controls.Zip(imported.ControlNames,
            (control, name) => control.Name == name && (CourseControl.ParseCode(name) is not int code || control.Code == code)).All(match => match);
    }

    public void SetGroupSelectionEnabled(bool enabled)
    {
        _canSelectGroup = enabled && MatchingCourse is not null;
        OnPropertyChanged(nameof(CanSelect));
    }

    public CourseImportChange? GetChange(IReadOnlyDictionary<string, int> stationCodes)
    {
        if (!IsSelected || Choice is null)
            return null;

        var controls = Course.ControlNames.Select(name => new CourseControl(name,
            CourseControl.ParseCode(name) ?? stationCodes[name])).ToArray();
        return Choice.Action switch
        {
            CourseImportAction.Add => new(Course.Name, controls),
            CourseImportAction.Rename => new(NewName, controls),
            CourseImportAction.Replace when _target is { } target => new(target.Course.Name, controls, target),
            _ => null
        };
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
