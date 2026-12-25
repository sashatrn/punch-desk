using Microsoft.Data.Sqlite;
using PunchDesk.Data;
using Xunit;

namespace PunchDesk.Tests;

public sealed partial class RelayTests : IDisposable
{
    private static readonly DateOnly Date = new(2027, 5, 1);
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("punchdesk-relay-test-");
    private EventStore Open() => new(Path.Combine(_directory.FullName, "race.db"));

    [Fact]
    public void RelaySetupAndClipboardKeepAnOrderedRosterAndLeaveIndividualFormatsUnchanged()
    {
        var store = Open();
        var classic = store.AddCompetition("Класика", Date);
        var race = store.AddCompetition("Естафета", Date, CompetitionFormat.Relay);
        Assert.True(Assert.Single(store.GetCompetitions(), item => item.Id == race).IsRelay);
        Assert.False(Assert.Single(store.GetCompetitions(), item => item.Id == classic).IsRelay);
        Assert.Throws<RegistrationException>(() => store.AddStage(race, "День 2", Date.AddDays(1)));

        var first = store.AddCourse(race, "Перша", "31");
        var second = store.AddCourse(race, "Друга", "32");
        var group = store.AddClass(race, "Відкрита", first);
        store.SaveRelayGroup(race, group, new TimeOnly(10, 0), [first, second]);
        var table = ClipboardTable.Parse("Прізвище\tІм’я\tГрупа\tКоманда\t№ команди\tЕтап\tЧип\n" +
            "Лис\tОлена\tВідкрита\tСвітанок\t8\t2\t8000002\n" +
            "Сова\tІван\t\tСвітанок\t8\t1\t8000001");
        var mapping = Enumerable.Range(0, ClipboardTable.FieldCount).Select(field => table.DefaultColumn(field, true, true, true)).ToArray();
        var rows = table.CreateRows(mapping, true);
        var preview = store.PreviewRelayImport(race, rows);
        Assert.All(rows, row => Assert.Empty(row.Error));
        store.ImportRelayParticipants(race, rows, preview);
        var team = Assert.Single(Open().GetRelayTeams(race));
        Assert.Equal(8, team.Number);
        Assert.Equal(new[] { "Сова Іван", "Лис Олена" }, team.Members.Select(member => member.Name));
        Assert.Equal(new[] { 2, 1 }, store.GetParticipants(race).Select(row => row.RelayLeg!.Value));
        Assert.Throws<RegistrationException>(() => store.GetCourseRemoval(race, second));

        var duplicate = new ParticipantRow { FamilyName = "Петренко", GivenName = "Петро", ImportTeamNumber = "8", ImportRelayLeg = "2" };
        var invalid = store.PreviewRelayImport(race, [duplicate]);
        Assert.Contains("зайнятий", duplicate.Error);
        Assert.Throws<RegistrationException>(() => store.ImportRelayParticipants(race, [duplicate], invalid));
        Assert.Equal(2, store.GetParticipants(race).Count);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _directory.Delete(recursive: true);
    }
}
