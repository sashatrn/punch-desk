using System.Globalization;
using PunchDesk.Data;
using Xunit;

namespace PunchDesk.Tests;

public sealed partial class RelayTests
{
    private static long CreateRelayField(EventStore store)
    {
        var race = store.AddCompetition("Естафета", Date, CompetitionFormat.Relay);
        var course1 = store.AddCourse(race, "Перша", "31 32");
        var course2 = store.AddCourse(race, "Друга", "40 41 42");
        var group = store.AddClass(race, "Відкрита", course1);
        store.SaveRelayGroup(race, group, new TimeOnly(10, 0), [course1, course2]);

        store.AddParticipants(race, Enumerable.Range(1, 6).Select(number => new ParticipantRow
        {
            FamilyName = "Коваль", GivenName = number.ToString(CultureInfo.InvariantCulture), ClassName = "Відкрита",
            Chip = (8_000_000 + number).ToString(CultureInfo.InvariantCulture)
        }).ToArray());
        var roster = store.GetParticipants(race);
        for (var index = 0; index < 3; index++)
            store.SaveRelayTeam(race, null, index + 1, $"Команда {index + 1}", group,
                new Dictionary<int, long> { [1] = roster[index * 2].Id, [2] = roster[index * 2 + 1].Id });
        return race;
    }

    private static void SimulateRelay(EventStore store, long race)
    {
        var snapshot = store.GetRelaySnapshot(race)!;
        var samples = ReadoutSimulation.CreateRelaySamples(snapshot, store.GetParticipants(race));
        var received = TeamRogaineResults.ResolveStart(Date, new TimeOnly(12, 0))!.Value;
        var first = store.StartReadoutSimulation(race, samples.Dequeue().CreateReadout(received, 0));
        Assert.Equal(8_000_006, store.GetReadouts(race)[0].Chip);
        Assert.NotNull(store.GetRelaySnapshot(race)!.Teams[2].Legs[1].ReadoutId);
        var sequence = 0;
        while (samples.TryDequeue(out var sample))
            store.AddSimulatedReadout(race, first.RunId, sample.CreateReadout(received.AddSeconds(++sequence), sequence));
    }

    [Fact]
    public void SimulationUsesFinishHandoverAndRecalculatesWhenReadoutIsDeletedOrRestored()
    {
        var store = Open();
        var race = CreateRelayField(store);
        SimulateRelay(store, race);
        var snapshot = store.GetRelaySnapshot(race)!;
        Assert.True(snapshot.Simulated);
        var first = snapshot.Teams[0];
        Assert.Equal("OK", first.Status);
        Assert.Equal(first.Legs[0].Finish, first.Legs[1].Start);
        Assert.Equal(first.Legs[1].Finish - first.Legs[0].Start, first.Elapsed);
        Assert.Null(store.GetReadouts(race).Single(row => row.Chip == 8_000_002).Start);
        Assert.Equal("Друга", first.Legs[1].Course!.Name);
        Assert.True(Assert.Single(store.GetCourseImportTargets(race), item => item.Course.Name == "Друга").HasReadouts);
        Assert.Null(snapshot.Teams[2].Elapsed);
        Assert.Contains("40", snapshot.Teams[2].Status);

        var id = first.Legs[0].ReadoutId!.Value;
        store.SetReadoutDeleted(race, id, true);
        var pending = store.GetRelaySnapshot(race)!.Teams[0];
        Assert.Null(pending.Elapsed);
        Assert.Equal("Очікує передачу естафети", pending.Legs[1].Status);
        store.SetReadoutDeleted(race, id, false);
        Assert.Equal(first.Elapsed, store.GetRelaySnapshot(race)!.Teams[0].Elapsed);
        Assert.Equal(6, store.RollbackSimulatedReadouts(race));
        Assert.All(store.GetRelaySnapshot(race)!.Teams, team => Assert.Null(team.Elapsed));
    }

    [Fact]
    public void TestRelayHasConfiguredGroupsAndCanStartSimulation()
    {
        var store = Open();
        var race = store.AddCompetition("Тестова естафета", Date, CompetitionFormat.Relay, isTest: true);
        var snapshot = store.GetRelaySnapshot(race)!;
        Assert.All(snapshot.Groups, group => Assert.Equal(3, group.LegCount));
        Assert.NotEmpty(snapshot.Teams);
        Assert.Equal(100, ReadoutSimulation.CreateRelaySamples(snapshot, store.GetParticipants(race)).Count);
    }
}
