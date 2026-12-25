using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace PunchDesk.Data;

internal sealed record IofControl(string Name, string Kind, GeoPosition? Position = null, MapPosition? MapPosition = null)
{
    internal int? Points { get; init; }
    internal ControlPoint ToPoint(int? code) => new(Name, code, Kind, Position, MapPosition);
}

internal sealed record IofCourse(string Name, IReadOnlyList<IofControl> Points, IReadOnlyList<IofControl> OtherPoints,
    string? Race, string? Issue = null, double? LengthMeters = null)
{
    internal string? Family { get; init; }
}

internal sealed record IofRelayCourseAssignment(int Bib, string Group, IReadOnlyList<IofCourse> Legs);

internal sealed record IofCourseFile(IReadOnlyList<IofCourse> Courses, bool HasClassAssignments)
{
    internal IReadOnlyList<IofRelayCourseAssignment> RelayAssignments { get; init; } = [];
    internal IReadOnlyList<string> RelayAssignmentErrors { get; init; } = [];
}

internal static class IofCourseImport
{
    private static readonly XNamespace Iof = "http://www.orienteering.org/datastandard/3.0";

    public static async Task<IofCourseFile> ReadAsync(Stream source, bool isRogaine = false)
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
        var relayAssignments = new List<IofRelayCourseAssignment>();
        var relayErrors = new List<string>();
        for (var index = 0; index < races.Length; index++)
        {
            var race = races[index];
            var raceNumber = (string?)race.Attribute("raceNumber");
            var raceLabel = races.Length > 1 || raceNumber is not null ? raceNumber ?? (index + 1).ToString() : null;
            var controls = race.Elements(Iof + "Control").Select(ReadControl).ToLookup(item => item.Name, StringComparer.Ordinal);
            var raceCourses = race.Elements(Iof + "Course").Select((course, position) =>
                ReadCourse(course, raceLabel, controls, courses.Count + position + 1, isRogaine) with
                { Family = course.Element(Iof + "CourseFamily")?.Value.Trim() }).ToArray();
            courses.AddRange(raceCourses);
            ReadRelayAssignments(race, raceCourses, relayAssignments, relayErrors);
        }

        if (courses.Count == 0)
            throw new RegistrationException("Файл IOF XML містить опис змагання, але в ньому немає дистанцій.");

        foreach (var duplicate in relayAssignments.GroupBy(assignment => assignment.Bib).Where(group => group.Count() > 1))
            relayErrors.Add($"Номер команди {duplicate.Key} трапляється у файлі кілька разів.");

        return new IofCourseFile(courses, races.Any(race => race.Elements(Iof + "ClassCourseAssignment").Any()))
        {
            RelayAssignments = relayAssignments,
            RelayAssignmentErrors = relayErrors
        };
    }

    private static void ReadRelayAssignments(XElement race, IReadOnlyList<IofCourse> courses,
        List<IofRelayCourseAssignment> assignments, List<string> errors)
    {
        var byName = courses.ToLookup(course => course.Name, StringComparer.Ordinal);
        foreach (var team in race.Elements(Iof + "TeamCourseAssignment"))
        {
            var bib = EventStore.ParsePositiveNumber(team.Element(Iof + "BibNumber")?.Value.Trim());
            if (bib is null)
            {
                errors.Add("У TeamCourseAssignment бракує додатного номера команди.");
                continue;
            }

            var legs = new SortedDictionary<int, IofCourse>();
            var families = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var leg in team.Elements(Iof + "TeamMemberCourseAssignment"))
            {
                var number = EventStore.ParsePositiveNumber(leg.Element(Iof + "Leg")?.Value.Trim());
                var name = leg.Element(Iof + "CourseName")?.Value.Trim() ?? "";
                var matches = byName[name].Take(2).ToArray();
                if (number is not int legNumber || matches is not [var course] || course.Issue is not null || !legs.TryAdd(legNumber, course))
                {
                    errors.Add($"Команда № {bib} · некоректний етап або невідома чи неоднозначна дистанція «{name}».");
                    continue;
                }

                var family = leg.Element(Iof + "CourseFamily")?.Value.Trim();
                if (string.IsNullOrWhiteSpace(family))
                    family = course.Family;
                if (!string.IsNullOrWhiteSpace(family))
                    families.Add(family);
                if (!string.IsNullOrWhiteSpace(course.Family) && !string.IsNullOrWhiteSpace(family) &&
                    !string.Equals(course.Family, family, StringComparison.OrdinalIgnoreCase))
                    errors.Add($"Команда № {bib} · група дистанції «{name}» не збігається з CourseFamily призначення.");
            }

            var group = team.Element(Iof + "ClassName")?.Value.Trim();
            if (string.IsNullOrWhiteSpace(group) && families.Count == 1)
                group = families.Single();
            if (string.IsNullOrWhiteSpace(group) || legs.Count < 2 || !legs.Keys.SequenceEqual(Enumerable.Range(1, legs.Count)))
            {
                errors.Add($"Команда № {bib} · потрібні група й щонайменше два послідовно пронумеровані етапи.");
                continue;
            }

            assignments.Add(new IofRelayCourseAssignment(bib.Value, group, legs.Values.ToArray()));
        }
    }

    private static IofControl ReadControl(XElement item)
    {
        var name = item.Element(Iof + "Id")?.Value.Trim() ?? "";
        var kind = (string?)item.Attribute("type") ?? "Control";
        var geo = item.Element(Iof + "Position");
        var map = item.Element(Iof + "MapPosition");
        var position = ReadCoordinate(geo, "lat") is >= -90 and <= 90 and double latitude &&
            ReadCoordinate(geo, "lng") is >= -180 and <= 180 and double longitude ? new GeoPosition(latitude, longitude) : null;
        var unit = (string?)map?.Attribute("unit") ?? "mm";
        var mapPosition = unit is "mm" or "px" && ReadCoordinate(map, "x") is { } x && ReadCoordinate(map, "y") is { } y
            ? new MapPosition(x, y, unit) : null;
        return new IofControl(name, kind, position, mapPosition);
    }

    private static double? ReadCoordinate(XElement? element, string attribute) =>
        double.TryParse((string?)element?.Attribute(attribute), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
        && double.IsFinite(value) ? value : null;

    private static IofCourse ReadCourse(XElement course, string? race, ILookup<string, IofControl> controls, int number, bool isRogaine)
    {
        var name = course.Element(Iof + "Name")?.Value.Trim();
        if (string.IsNullOrEmpty(name))
            return new IofCourse($"Дистанція №{number}", [], [], race, "У файлі бракує назви.");

        var lengthText = course.Element(Iof + "Length")?.Value;
        double? lengthMeters = double.TryParse(lengthText, NumberStyles.Float, CultureInfo.InvariantCulture, out var length)
            && double.IsFinite(length) && length >= 0 ? length : null;

        var points = new List<IofControl>();
        var otherPoints = new List<IofControl>();
        foreach (var point in course.Elements(Iof + "CourseControl"))
        {
            var ids = point.Elements(Iof + "Control").Select(item => item.Value.Trim()).ToArray();
            if (ids.Length == 0 || ids.Any(string.IsNullOrEmpty))
                return Invalid("У файлі бракує коду контрольної точки.");

            var explicitType = (string?)point.Attribute("type");
            var types = explicitType is null
                ? ids.SelectMany(id => controls[id].Select(control => control.Kind).DefaultIfEmpty("Control")).Distinct(StringComparer.Ordinal).ToArray()
                : [explicitType];
            if (types.Length == 1 && types[0] is "Start" or "Finish" or "CrossingPoint" or "EndOfMarkedRoute")
            {
                foreach (var id in ids)
                    otherPoints.AddRange(controls[id].Where(control => control.Position is not null || control.MapPosition is not null)
                        .Select(control => control with { Kind = types[0] }));
                continue;
            }

            if (ids.Length > 1)
                return Invalid("Альтернативні КП. Звірка потребує одного коду для кожної точки.");
            if (types.Length != 1 || types[0] != "Control")
                return Invalid($"Невідомий або неоднозначний тип точки «{ids[0]}».");
            if (((string?)point.Attribute("randomOrder"))?.Trim() is { } order && order is not ("0" or "false")
                && (!isRogaine || order is not ("1" or "true")))
                return Invalid("Дистанція містить КП з довільним порядком проходження.");
            int? pointsForControl = null;
            if (point.Element(Iof + "Score") is { } score)
            {
                if (!isRogaine)
                    return Invalid("Дистанція містить нарахування балів за КП.");
                if (!int.TryParse(score.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < 0)
                    return Invalid($"Бали за КП «{ids[0]}» мають бути цілим невід’ємним числом.");
                pointsForControl = value;
            }

            var definitions = controls[ids[0]].Select(control => control with { Kind = "Control" }).Distinct().ToArray();
            if (definitions.Length > 1)
                return Invalid($"КП «{ids[0]}» має кілька різних описів в одному етапі.");
            var control = definitions.SingleOrDefault() ?? new IofControl(ids[0], "Control");
            points.Add(control with { Points = pointsForControl });
        }

        return points.Count == 0 ? Invalid("Дистанція не містить жодного КП.") :
            new IofCourse(name, points, otherPoints, race, LengthMeters: lengthMeters);

        IofCourse Invalid(string issue) => new(name, [], [], race, issue);
    }
}
