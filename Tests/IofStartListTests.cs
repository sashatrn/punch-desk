using System.Xml.Linq;
using PunchDesk.Data;
using PunchDesk.Reports;
using Xunit;

namespace PunchDesk.Tests;

public sealed class IofStartListTests : IDisposable
{
    private static readonly XNamespace Iof = "http://www.orienteering.org/datastandard/3.0";
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("punchdesk-iof-start-list-");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExportIncludesTheSavedProtocolAndParticipantsWithoutStartTimes(bool assignStart)
    {
        var store = new EventStore(Path.Combine(_directory.FullName, "test.db"));
        var race = store.AddCompetition("Весна & ліс", new DateOnly(2028, 2, 29));
        store.ImportCourses(race, [new("Довга", [new("31", 31)], LengthMeters: 4200.5)]);
        store.AddCourse(race, "Коротка", "33");
        var courses = store.GetCourses(race).ToDictionary(course => course.Name, course => course.Id);
        store.AddClass(race, "Еліта", courses["Довга"]);
        store.AddClass(race, "Юніори", courses["Коротка"]);
        store.AddParticipants(race,
        [
            new() { FamilyName = "Де Ля Круз", GivenName = "Анна Марія", Club = "Клуб <Ліс>", ClassName = "Еліта", Chip = "8022228" },
            new() { FamilyName = "Бондар", GivenName = "Олег", ClassName = "Еліта", Chip = "8002886" },
            new() { FamilyName = "Коваль", GivenName = "Ірина", ClassName = "Юніори" }
        ]);
        if (assignStart)
        {
            var original = store.GetStartProtocol(race);
            var entry = Assert.Single(original.Entries, row => row.FamilyName == "Де Ля Круз");
            store.SetParticipantStart(race, entry, new TimeOnly(10, 0));
            var assigned = Assert.Single(store.GetStartProtocol(race).Entries, row => row.ParticipantId == entry.ParticipantId);
            store.SetParticipantStart(race, assigned, new TimeOnly(10, 2, 30));
        }

        var competition = Assert.Single(store.GetCompetitions());
        using var output = new MemoryStream(IofStartList.Create(competition, store.GetStartProtocol(race)));
        var root = XDocument.Load(output).Root!;
        Assert.Equal(Iof + "StartList", root.Name);
        Assert.Equal("3.0", (string?)root.Attribute("iofVersion"));
        var raceElement = root.Element(Iof + "Event")!;
        Assert.Equal("Весна & ліс", (string?)raceElement.Element(Iof + "Name"));
        var raceStart = raceElement.Element(Iof + "StartTime")!;
        Assert.Equal("2028-02-29", (string?)raceStart.Element(Iof + "Date"));
        Assert.Equal(assignStart ? "10:02:30" : null, (string?)raceStart.Element(Iof + "Time"));

        var classes = root.Elements(Iof + "ClassStart")
            .ToDictionary(group => (string)group.Element(Iof + "Class")!.Element(Iof + "Name")!);
        Assert.Equal(2, classes.Count);
        var elite = classes["Еліта"];
        var longCourse = elite.Element(Iof + "Course")!;
        Assert.Equal("Довга", (string?)longCourse.Element(Iof + "Name"));
        Assert.Equal("4200.5", (string?)longCourse.Element(Iof + "Length"));
        var byFamily = elite.Elements(Iof + "PersonStart")
            .ToDictionary(person => (string)person.Element(Iof + "Person")!.Element(Iof + "Name")!.Element(Iof + "Family")!);
        Assert.Equal(2, byFamily.Count);
        var anna = byFamily["Де Ля Круз"];
        var annaName = anna.Element(Iof + "Person")!.Element(Iof + "Name")!;
        Assert.Equal("Анна Марія", (string?)annaName.Element(Iof + "Given"));
        Assert.Equal("Клуб <Ліс>", (string?)anna.Element(Iof + "Organisation")!.Element(Iof + "Name"));
        var annaStart = anna.Element(Iof + "Start")!;
        Assert.Equal(assignStart ? "2028-02-29T10:02:30" : null, (string?)annaStart.Element(Iof + "StartTime"));
        var card = annaStart.Element(Iof + "ControlCard")!;
        Assert.Equal("8022228", card.Value);
        Assert.Equal("SI", (string?)card.Attribute("punchingSystem"));

        var oleh = byFamily["Бондар"];
        Assert.Null(oleh.Element(Iof + "Organisation"));
        var olehStart = oleh.Element(Iof + "Start")!;
        Assert.Null(olehStart.Element(Iof + "StartTime"));
        Assert.Equal("8002886", (string?)olehStart.Element(Iof + "ControlCard"));

        var juniors = classes["Юніори"];
        Assert.Null(juniors.Element(Iof + "Course")!.Element(Iof + "Length"));
        var iryna = Assert.Single(juniors.Elements(Iof + "PersonStart"));
        Assert.Empty(iryna.Element(Iof + "Start")!.Elements());
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
