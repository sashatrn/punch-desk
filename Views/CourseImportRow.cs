using System.ComponentModel;
using PunchDesk.Data;

namespace PunchDesk.Views;

internal enum CourseImportAction { Skip, Add, Rename, Replace }

internal sealed record CourseImportOption(CourseImportAction Action, string Label);

internal sealed class CourseImportRow : INotifyPropertyChanged
{
    private static readonly CourseImportOption Skip = new(CourseImportAction.Skip, "Пропустити");
    private static readonly CourseImportOption Add = new(CourseImportAction.Add, "Додати");
    private static readonly CourseImportOption Rename = new(CourseImportAction.Rename, "Додати під іншою назвою");
    private static readonly CourseImportOption Replace = new(CourseImportAction.Replace, "Замінити наявну");

    private readonly CourseImportTarget? _target;
    private CourseImportOption? _choice;

    public CourseImportRow(IofCourse course, CourseImportTarget? target, bool repeatedName, string suggestedName)
    {
        Course = course;
        _target = target;
        NewName = suggestedName;
        if (course.Issue is not null)
        {
            Detail = course.Issue;
            Options = [Skip];
        }
        else if (target?.Course.Controls == course.Controls)
        {
            Detail = "Така дистанція з цими КП уже є у змаганні.";
            Options = [Skip];
        }
        else if (target is not null)
        {
            Detail = $"Наявна дистанція має інші КП: {target.Course.Controls}";
            Options = [Skip, Rename, Replace];
        }
        else
        {
            Detail = repeatedName ? "У файлі є ще одна дистанція з цією назвою." : "";
            Options = [Add, Skip, Rename];
        }

        _choice = target is null && course.Issue is null && !repeatedName ? Add : Skip;
    }

    public IofCourse Course { get; }
    public string DisplayName => Course.Race is { } race ? $"{Course.Name} · етап {race}" : Course.Name;
    public string ImportedControls => $"КП з файлу: {Course.Controls}";
    public bool HasControls => Course.Controls.Length > 0;
    public IReadOnlyList<CourseImportOption> Options { get; }
    public string Detail { get; }
    public bool HasDetail => Detail.Length > 0;
    public bool CanChoose => Options.Count > 1;
    public string NewName { get; set; }
    public bool IsRenaming => Choice?.Action == CourseImportAction.Rename;
    public bool IsReplacing => Choice?.Action == CourseImportAction.Replace;
    public bool IsSelected => Choice?.Action is CourseImportAction.Add or CourseImportAction.Rename or CourseImportAction.Replace;
    public bool WarnAboutReadouts => IsReplacing && _target?.HasReadouts == true;
    public Course? MatchingCourse => Course.Issue is null && _target?.Course.Controls == Course.Controls ? _target.Course : null;

    public CourseImportOption? Choice
    {
        get => _choice;
        set
        {
            if (_choice == value)
                return;
            _choice = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Choice)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsRenaming)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(WarnAboutReadouts)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public CourseImportChange? GetChange() => Choice?.Action switch
    {
        CourseImportAction.Add => new(Course.Name, Course.Controls),
        CourseImportAction.Rename => new(NewName, Course.Controls),
        CourseImportAction.Replace when _target is { } target => new(target.Course.Name, Course.Controls, target),
        _ => null
    };
}
