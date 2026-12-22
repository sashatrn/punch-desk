using System.Globalization;
using System.Xml.Linq;
using PunchDesk.Data;

namespace PunchDesk.Reports;

internal static class IofStartList
{
    private static readonly XNamespace Iof = "http://www.orienteering.org/datastandard/3.0";

    internal static byte[] Create(Competition competition, StartProtocol protocol)
    {
        var firstStart = protocol.Entries.Min(entry => entry.Time);
        var groups = protocol.Entries.GroupBy(entry => entry.GroupId);
        var document = new XDocument(new XElement(Iof + "StartList",
            new XAttribute("iofVersion", "3.0"),
            new XAttribute("creator", "PunchDesk"),
            new XElement(Iof + "Event",
                new XElement(Iof + "Name", competition.Name),
                new XElement(Iof + "StartTime",
                    new XElement(Iof + "Date", competition.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                    firstStart is { } time
                        ? new XElement(Iof + "Time", time.ToString("HH:mm:ss", CultureInfo.InvariantCulture)) : null)),
            groups.Select(group => CreateClassStart(group, competition.Date))));

        using var output = new MemoryStream();
        document.Save(output);
        return output.ToArray();
    }

    private static XElement CreateClassStart(IGrouping<long, StartProtocolEntry> group, DateOnly date)
    {
        var entry = group.First();
        return new XElement(Iof + "ClassStart",
            new XElement(Iof + "Class", new XElement(Iof + "Name", entry.Group)),
            new XElement(Iof + "Course", new XElement(Iof + "Name", entry.CourseName),
                entry.CourseLengthMeters is { } length ? new XElement(Iof + "Length", length) : null),
            group.OrderBy(person => !person.Time.HasValue).ThenBy(person => person.Time)
                .Select(person => CreatePersonStart(person, date)));
    }

    private static XElement CreatePersonStart(StartProtocolEntry entry, DateOnly date) => new(Iof + "PersonStart",
        new XElement(Iof + "Person", new XElement(Iof + "Name",
            new XElement(Iof + "Family", entry.FamilyName), new XElement(Iof + "Given", entry.GivenName))),
        string.IsNullOrWhiteSpace(entry.Club) ? null
            : new XElement(Iof + "Organisation", new XElement(Iof + "Name", entry.Club)),
        new XElement(Iof + "Start",
            entry.Time is { } time ? new XElement(Iof + "StartTime", date.ToDateTime(time)) : null,
            entry.Chip is { } chip ? new XElement(Iof + "ControlCard", new XAttribute("punchingSystem", "SI"), chip) : null));
}
