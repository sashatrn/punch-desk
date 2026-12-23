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
    private string _importedControls = "";

    public CourseImportRow(IofCourse course, CourseImportTarget? target, bool repeatedName, bool hasNamesakeGroup,
        string suggestedName, bool addsPoints = false)
    {
        Course = course;
        _target = target;
        NewName = suggestedName;
        var sameControls = target is not null && MatchesCourse(target.Course, course);
        var updatesLength = course.LengthMeters is { } length && length != target?.Course.LengthMeters;
        if (course.Issue is not null)
        {
            Detail = course.Issue;
            Options = [];
        }
        else if (target is not null && sameControls && !updatesLength && !addsPoints &&
            !course.Points.Concat(course.OtherPoints).Any(point => point.Position is not null || point.MapPosition is not null))
        {
            Detail = "Така дистанція з цими КП уже є у змаганні.";
            Options = [];
            MatchingCourse = hasNamesakeGroup ? null : target.Course;
            _isSelected = MatchingCourse is not null;
        }
        else if (target is not null)
        {
            Detail = sameControls ? (addsPoints ? "Дистанція вже є. Виберіть заміну, щоб додати бали за КП."
                : updatesLength ? "Дистанція вже є. Щоб оновити довжину, виберіть заміну."
                : "Дистанція вже є. Для імпорту координат виберіть заміну.")
                : $"Коди КП наявної дистанції: {target.Course.Controls}";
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
    public string DisplayName
    {
        get
        {
            var name = Data.Course.FormatDisplayName(Course.Name, Course.LengthMeters);
            return Course.Race is { } race ? $"{name} · етап {race}" : name;
        }
    }
    public string ImportedControls => _importedControls;
    public bool HasControls => Course.Points.Count > 0;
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
        return controls.Length == imported.Points.Count && controls.Zip(imported.Points,
            (control, point) => CourseControl.ParseCode(point.Name) is { } code ? control.Code == code : control.Name == point.Name).All(match => match);
    }

    public void SetGroupSelectionEnabled(bool enabled)
    {
        _canSelectGroup = enabled && MatchingCourse is not null;
        OnPropertyChanged(nameof(CanSelect));
    }

    public void ShowCodes(Func<string, int?> resolve)
    {
        _importedControls = $"Коди КП: {string.Join(' ', Course.Points.Select(point => resolve(point.Name) is { } code
            ? CourseControl.FormatCode(code) : "—"))}";
        OnPropertyChanged(nameof(ImportedControls));
    }

    public CourseImportChange? GetChange(Func<string, int?> resolve)
    {
        if (!IsSelected || Choice is null)
            return null;

        var controls = Course.Points.Select(point => new CourseControl(point.Name, resolve(point.Name)!.Value)
        {
            Position = point.Position,
            MapPosition = point.MapPosition,
            Points = point.Points
        }).ToArray();
        var otherPoints = Course.OtherPoints.Select(point => point.ToPoint(CourseControl.ParseCode(point.Name))).ToArray();
        return Choice.Action switch
        {
            CourseImportAction.Add => new(Course.Name, controls, OtherPoints: otherPoints, LengthMeters: Course.LengthMeters),
            CourseImportAction.Rename => new(NewName, controls, OtherPoints: otherPoints, LengthMeters: Course.LengthMeters),
            CourseImportAction.Replace when _target is { } target => new(target.Course.Name, controls, target, otherPoints, Course.LengthMeters),
            _ => null
        };
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
