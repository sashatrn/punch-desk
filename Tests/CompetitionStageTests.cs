using System.Text.Json;
using Microsoft.Data.Sqlite;
using PdfSharp.Pdf.IO;
using PunchDesk.Data;
using PunchDesk.Reports;
using Xunit;

namespace PunchDesk.Tests;

public sealed class CompetitionStageTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("punchdesk-stages-");
    private string DatabasePath => Path.Combine(_directory.FullName, "test.db");
    private static readonly DateOnly RaceDate = new(2027, 4, 17);
    private static readonly DateTimeOffset Start = new(2027, 4, 17, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void OpeningALegacyDatabaseAssignsDaysWithoutChangingProtocolsOrReadoutHistory()
    {
        var store = new EventStore(DatabasePath);
        var active = SetUpCompetition(store, isTest: false);
        var trashed = SetUpCompetition(store, isTest: true);
        store.SetCompetitionTrashed(trashed.Id, trashed: true);
        var initialProtocol = store.GetStartProtocol(active.Id);
        var initialResults = SerializeResults(store, active.Id);
        var initialStartList = IofStartList.Create(active, initialProtocol);
        var initialReadouts = store.GetReadouts(active.Id, includeDeleted: true);

        using (var connection = OpenDatabase())
        using (var legacy = connection.CreateCommand())
        {
            // Remove the stage schema to reproduce the previous release with the same competition data.
            legacy.CommandText = """
                ALTER TABLE courses DROP COLUMN stage_id;
                ALTER TABLE card_readouts DROP COLUMN stage_id;
                ALTER TABLE participant_starts DROP COLUMN stage_id;
                ALTER TABLE start_protocol_preferences DROP COLUMN stage_id;
                ALTER TABLE start_group_priorities DROP COLUMN stage_id;
                ALTER TABLE start_group_minimum_intervals DROP COLUMN stage_id;
                DROP TABLE competition_stages;
                """;
            legacy.ExecuteNonQuery();
        }

        store = new EventStore(DatabasePath);
        var stage = AssertSingleStage(store, active);
        var trashedStage = AssertSingleStage(store, trashed);
        Assert.NotEqual(stage.Id, trashedStage.Id);
        AssertStageData(stage, expectedCourses: 1);
        AssertStageData(trashedStage, expectedCourses: 3);
        Assert.Equal(initialProtocol.Entries, store.GetStartProtocol(active.Id).Entries);
        Assert.Equal(initialProtocol.GroupPriority, store.GetStartProtocol(active.Id).GroupPriority);
        Assert.Equal(initialResults, SerializeResults(store, active.Id));
        Assert.Equal(initialReadouts, store.GetReadouts(active.Id, includeDeleted: true));
        Assert.Equal(initialStartList, IofStartList.Create(active, store.GetStartProtocol(active.Id)));
        Assert.Equal(trashed.Id, Assert.Single(store.GetTrashedCompetitions()).Id);

        store = new EventStore(DatabasePath);
        Assert.Equal(stage, AssertSingleStage(store, active));
        store.PermanentlyDeleteCompetition(trashed.Id);
        Assert.Empty(store.GetStages(trashed.Id));
        AssertStageData(stage, expectedCourses: 1);
    }

    [Fact]
    public void ANewSingleDayStoresAllRaceDataOnItsAutomaticStageAndExportsNormally()
    {
        var store = new EventStore(DatabasePath);
        var race = SetUpCompetition(store, isTest: false);
        var stage = AssertSingleStage(store, race);
        AssertStageData(stage, expectedCourses: 1);

        var protocol = store.GetStartProtocol(race.Id);
        Assert.Equal(new TimeOnly(10, 2, 30), Assert.Single(protocol.Entries).Time);
        var result = Assert.Single(Assert.Single(store.GetResults(race.Id)!.Groups).Rows);
        Assert.Equal(ReadoutStatus.Ok, result.Status);
        Assert.Equal(TimeSpan.FromMinutes(20), result.Elapsed);
        using var startPdf = PdfReader.Open(new MemoryStream(StartProtocolPdf.Create(race, protocol, StartProtocolFormat.Group)),
            PdfDocumentOpenMode.Import);
        using var resultsPdf = PdfReader.Open(new MemoryStream(ResultsPdf.Create(IndividualResultsReport.From(store.GetResults(race.Id)!))),
            PdfDocumentOpenMode.Import);
        Assert.Equal(1, startPdf.PageCount);
        Assert.Equal(1, resultsPdf.PageCount);
    }

    private static Competition SetUpCompetition(EventStore store, bool isTest)
    {
        var race = isTest ? store.AddTestCompetition("Тестовий старт", RaceDate.AddDays(1))
            : store.AddCompetition("Весняний старт", RaceDate);
        if (!isTest)
        {
            store.AddCourse(race, "Довга", "31 42");
            store.AddClass(race, "Еліта", Assert.Single(store.GetCourses(race)).Id);
            store.AddParticipants(race, [new ParticipantRow
                { FamilyName = "Коваль", GivenName = "Ірина", ClassName = "Еліта", Club = "Ліс", Chip = "810001" }]);
        }

        var protocol = store.GetStartProtocol(race);
        var groupId = protocol.Entries[0].GroupId;
        var times = protocol.Entries.Where(item => item.GroupId == groupId)
            .Select((item, index) => new StartAssignment(item.ParticipantId, new TimeOnly(10, 1).AddMinutes(index))).ToArray();
        store.SaveStartProtocol(protocol, [groupId], times, 2, minimumGroupIntervalSeconds: 60, groupPriority: [groupId]);
        if (!isTest)
            store.SetParticipantStart(race, Assert.Single(store.GetStartProtocol(race).Entries), new TimeOnly(10, 2, 30));

        var input = new CardReadoutInput(810001, Start.AddMinutes(21), Start, Start.AddMinutes(20),
            [new(31, Start.AddMinutes(5)), new(42, Start.AddMinutes(10))]);
        store.AddReadout(race, input);
        var deleted = store.AddReadout(race, input with { ReceivedAt = Start.AddMinutes(25) });
        store.SetReadoutDeleted(race, deleted, deleted: true);
        return Assert.Single(store.GetCompetitions(), item => item.Id == race);
    }

    private static CompetitionStage AssertSingleStage(EventStore store, Competition race)
    {
        var stage = Assert.Single(store.GetStages(race.Id));
        Assert.Equal(1, stage.Number);
        Assert.Equal(race.Date, stage.Date);
        Assert.Equal(race.Id, stage.CompetitionId);
        return stage;
    }

    private void AssertStageData(CompetitionStage stage, int expectedCourses)
    {
        using var connection = OpenDatabase();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT (SELECT COUNT(*) FROM courses WHERE competition_id = $event AND stage_id = $stage),
                   (SELECT COUNT(*) FROM card_readouts WHERE competition_id = $event AND stage_id = $stage),
                   (SELECT COUNT(*) FROM participant_starts s JOIN participants p ON p.id = s.participant_id
                    WHERE p.competition_id = $event AND s.stage_id = $stage),
                   (SELECT COUNT(*) FROM start_protocol_preferences WHERE competition_id = $event AND stage_id = $stage),
                   (SELECT COUNT(*) FROM start_group_priorities WHERE competition_id = $event AND stage_id = $stage),
                   (SELECT COUNT(*) FROM start_group_minimum_intervals WHERE competition_id = $event AND stage_id = $stage)
            """;
        command.Parameters.AddWithValue("$event", stage.CompetitionId);
        command.Parameters.AddWithValue("$stage", stage.Id);
        using var row = command.ExecuteReader();
        Assert.True(row.Read());
        Assert.Equal(expectedCourses, row.GetInt32(0));
        Assert.Equal(2, row.GetInt32(1));
        Assert.True(row.GetInt32(2) > 0);
        Assert.Equal(1, row.GetInt32(3));
        Assert.Equal(1, row.GetInt32(4));
        Assert.Equal(1, row.GetInt32(5));
    }

    private SqliteConnection OpenDatabase()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabasePath, ForeignKeys = true }.ToString());
        connection.Open();
        connection.CreateCollation("UNICODE_NOCASE", StringComparer.OrdinalIgnoreCase.Compare);
        return connection;
    }

    private static string SerializeResults(EventStore store, long eventId) =>
        JsonSerializer.Serialize(IndividualResultsReport.From(store.GetResults(eventId)!));

    public void Dispose() => _directory.Delete(recursive: true);
}
