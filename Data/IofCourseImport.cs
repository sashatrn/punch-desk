using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace PunchDesk.Data;

internal sealed record IofCourse(string Name, string Controls, string? Race, string? Issue = null);

internal sealed record IofCourseFile(IReadOnlyList<IofCourse> Courses, bool HasClassAssignments);

internal static class IofCourseImport
{
    private static readonly XNamespace Iof = "http://www.orienteering.org/datastandard/3.0";

    public static async Task<IofCourseFile> ReadAsync(Stream source)
    {
        using var reader = XmlReader.Create(source, new XmlReaderSettings
        {
            Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null
        });

        XElement? root;
        try
        {
            root = (await XDocument.LoadAsync(reader, LoadOptions.None, CancellationToken.None).ConfigureAwait(false)).Root;
        }
        catch (XmlException error)
        {
            throw new RegistrationException($"Не вдалося прочитати XML. {error.Message}");
        }

        if (root?.Name != Iof + "CourseData" || (string?)root.Attribute("iofVersion") != "3.0")
            throw new RegistrationException("Виберіть файл дистанцій CourseData у форматі IOF XML 3.0.");

        var races = root.Elements(Iof + "RaceCourseData").ToArray();
        var courses = new List<IofCourse>();
        for (var index = 0; index < races.Length; index++)
        {
            var race = races[index];
            var raceNumber = (string?)race.Attribute("raceNumber");
            var raceLabel = races.Length > 1 || raceNumber is not null ? raceNumber ?? (index + 1).ToString() : null;
            var controlTypes = race.Elements(Iof + "Control").ToLookup(
                item => item.Element(Iof + "Id")?.Value.Trim() ?? "",
                item => (string?)item.Attribute("type") ?? "Control", StringComparer.Ordinal);
            foreach (var course in race.Elements(Iof + "Course"))
                courses.Add(ReadCourse(course, raceLabel, controlTypes, courses.Count + 1));
        }

        if (courses.Count == 0)
            throw new RegistrationException("Файл IOF XML містить опис змагання, але в ньому немає дистанцій.");

        return new IofCourseFile(courses, races.Any(race => race.Elements(Iof + "ClassCourseAssignment").Any()));
    }

    private static IofCourse ReadCourse(XElement course, string? race, ILookup<string, string> controlTypes, int number)
    {
        var name = course.Element(Iof + "Name")?.Value.Trim();
        if (string.IsNullOrEmpty(name))
            return new IofCourse($"Дистанція №{number}", "", race, "У файлі бракує назви.");

        var codes = new List<string>();
        foreach (var point in course.Elements(Iof + "CourseControl"))
        {
            var ids = point.Elements(Iof + "Control").Select(item => item.Value.Trim()).ToArray();
            if (ids.Length == 0 || ids.Any(string.IsNullOrEmpty))
                return Invalid("У файлі бракує коду контрольної точки.");

            var explicitType = (string?)point.Attribute("type");
            var types = explicitType is null
                ? ids.SelectMany(id => controlTypes[id].DefaultIfEmpty("Control")).Distinct(StringComparer.Ordinal).ToArray()
                : [explicitType];
            if (types.Length == 1 && types[0] is "Start" or "Finish" or "CrossingPoint" or "EndOfMarkedRoute")
                continue;

            if (ids.Length > 1)
                return Invalid("Альтернативні КП. Звірка потребує одного коду для кожної точки.");
            if (types.Length != 1 || types[0] != "Control")
                return Invalid($"Невідомий або неоднозначний тип точки «{ids[0]}».");
            if (((string?)point.Attribute("randomOrder"))?.Trim() is { } order && order is not ("0" or "false"))
                return Invalid("Дистанція містить КП з довільним порядком проходження.");
            if (point.Element(Iof + "Score") is not null)
                return Invalid("Дистанція містить нарахування балів за КП.");

            if (!int.TryParse(ids[0], NumberStyles.None, CultureInfo.InvariantCulture, out var code) || code <= 0)
                return Invalid($"Код КП «{ids[0]}» має бути цілим додатним числом.");

            codes.Add(code.ToString(CultureInfo.InvariantCulture));
        }

        return codes.Count == 0 ? Invalid("Дистанція не містить жодного КП.") : new IofCourse(name, string.Join(' ', codes), race);

        IofCourse Invalid(string issue) => new(name, "", race, issue);
    }
}
