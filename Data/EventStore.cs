using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

public sealed partial class EventStore
{
    private const int UniqueConstraint = 2067;
    private readonly string _connectionString;

    public EventStore(string databasePath)
    {
        var fullPath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = fullPath, ForeignKeys = true }.ToString();

        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, """
            CREATE TABLE IF NOT EXISTS competitions (
                id INTEGER PRIMARY KEY, name TEXT NOT NULL, race_date TEXT NOT NULL,
                is_test INTEGER NOT NULL DEFAULT 0 CHECK(is_test IN (0, 1)),
                result_scoring TEXT NOT NULL DEFAULT 'none',
                team_scoring TEXT NOT NULL DEFAULT 'none'
            );
            CREATE TABLE IF NOT EXISTS courses (
                id INTEGER PRIMARY KEY, competition_id INTEGER NOT NULL REFERENCES competitions(id),
                name TEXT NOT NULL COLLATE UNICODE_NOCASE,
                length_meters REAL CHECK(length_meters >= 0),
                UNIQUE(competition_id, name), UNIQUE(competition_id, id)
            );
            CREATE TABLE IF NOT EXISTS race_classes (
                id INTEGER PRIMARY KEY, competition_id INTEGER NOT NULL REFERENCES competitions(id),
                name TEXT NOT NULL COLLATE UNICODE_NOCASE, course_id INTEGER NOT NULL,
                team_category INTEGER NOT NULL DEFAULT 0 CHECK(team_category BETWEEN 0 AND 6),
                FOREIGN KEY(competition_id, course_id) REFERENCES courses(competition_id, id),
                UNIQUE(competition_id, name), UNIQUE(competition_id, id)
            );
            CREATE TABLE IF NOT EXISTS participants (
                id INTEGER PRIMARY KEY, competition_id INTEGER NOT NULL REFERENCES competitions(id),
                class_id INTEGER NOT NULL, family_name TEXT NOT NULL,
                given_name TEXT NOT NULL, club_id INTEGER REFERENCES clubs(id), chip INTEGER CHECK(chip > 0),
                chip_rented INTEGER NOT NULL DEFAULT 0 CHECK(chip_rented IN (0, 1)),
                FOREIGN KEY(competition_id, class_id) REFERENCES race_classes(competition_id, id),
                UNIQUE(competition_id, chip)
            );
            CREATE TABLE IF NOT EXISTS participant_starts (
                participant_id INTEGER PRIMARY KEY REFERENCES participants(id) ON DELETE CASCADE,
                start_second INTEGER NOT NULL CHECK(start_second >= 0 AND start_second < 86400)
            );
            CREATE TABLE IF NOT EXISTS start_protocol_preferences (
                competition_id INTEGER PRIMARY KEY REFERENCES competitions(id) ON DELETE CASCADE,
                parallel_limit INTEGER NOT NULL CHECK(parallel_limit > 0),
                separate_shared_first_control INTEGER NOT NULL DEFAULT 1 CHECK(separate_shared_first_control IN (0, 1))
            );
            CREATE TABLE IF NOT EXISTS start_group_priorities (
                competition_id INTEGER NOT NULL, class_id INTEGER NOT NULL,
                position INTEGER NOT NULL CHECK(position >= 0),
                PRIMARY KEY(competition_id, position), UNIQUE(competition_id, class_id),
                FOREIGN KEY(competition_id, class_id) REFERENCES race_classes(competition_id, id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS start_group_minimum_intervals (
                competition_id INTEGER NOT NULL, class_id INTEGER NOT NULL,
                minimum_seconds INTEGER NOT NULL CHECK(minimum_seconds > 0 AND minimum_seconds < 86400),
                PRIMARY KEY(competition_id, class_id),
                FOREIGN KEY(competition_id, class_id) REFERENCES race_classes(competition_id, id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS desktop_preferences (
                id INTEGER PRIMARY KEY CHECK(id = 1),
                navigation_collapsed INTEGER NOT NULL CHECK(navigation_collapsed IN (0, 1))
            );
            CREATE TABLE IF NOT EXISTS reader_preferences (
                id INTEGER PRIMARY KEY CHECK(id = 1),
                port_name TEXT,
                rental_prompt_enabled INTEGER NOT NULL CHECK(rental_prompt_enabled IN (0, 1)),
                rental_prompt_volume INTEGER NOT NULL CHECK(rental_prompt_volume BETWEEN 0 AND 100)
            );
            CREATE TABLE IF NOT EXISTS grid_layouts (
                grid_key TEXT NOT NULL PRIMARY KEY,
                layout TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS recent_competitions (
                competition_id INTEGER PRIMARY KEY REFERENCES competitions(id) ON DELETE CASCADE,
                opened_order INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS pdf_appearance (
                competition_id INTEGER PRIMARY KEY REFERENCES competitions(id) ON DELETE CASCADE,
                left_logo BLOB, right_logo BLOB,
                chief_judge TEXT NOT NULL, secretary TEXT NOT NULL,
                logo_revision INTEGER NOT NULL DEFAULT 1
            );
            CREATE TABLE IF NOT EXISTS diploma_settings (
                competition_id INTEGER PRIMARY KEY REFERENCES competitions(id) ON DELETE CASCADE,
                layout TEXT NOT NULL, background BLOB, background_name TEXT
            );
            CREATE TABLE IF NOT EXISTS awards_settings (
                competition_id INTEGER PRIMARY KEY REFERENCES competitions(id) ON DELETE CASCADE,
                group_order TEXT NOT NULL
            );
            """);
        command.Transaction = transaction;
        command.ExecuteNonQuery();
        InitializeReadouts(connection, transaction);
        InitializeResults(connection, transaction);
        InitializeScoringRules(connection, transaction);
        InitializePrintPreferences(connection, transaction);
        InitializeStartProtocolPreferences(connection, transaction);
        InitializeParticipantStartNumber(connection, transaction);

        using var column = Command(connection, "SELECT COUNT(*) FROM pragma_table_info('competitions') WHERE name = 'is_test'");
        column.Transaction = transaction;
        if (column.ExecuteScalar() is 0L)
        {
            using var migrate = Command(connection, """
                ALTER TABLE competitions ADD COLUMN is_test INTEGER NOT NULL DEFAULT 0 CHECK(is_test IN (0, 1))
                """);
            migrate.Transaction = transaction;
            migrate.ExecuteNonQuery();
        }

        InitializeChipRental(connection, transaction);
        InitializeParticipantArchive(connection, transaction);
        InitializeClubs(connection, transaction);
        InitializeCompetitionTrash(connection, transaction);
        InitializeCourseLength(connection, transaction);
        InitializeCourseTimeLimit(connection, transaction);
        InitializeStages(connection, transaction);
        InitializeOverallResults(connection, transaction);
        InitializeRogaine(connection, transaction);
        InitializeTeamRogaine(connection, transaction);
        InitializeRelay(connection, transaction);
        InitializeControlPoints(connection, transaction);
        transaction.Commit();
        UpgradeStageBindings(connection);
    }

    private static void InitializeChipRental(SqliteConnection connection, SqliteTransaction transaction)
    {
        foreach (var table in new[] { "participants", "card_readouts" })
        {
            using var column = Command(connection, $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = 'chip_rented'");
            column.Transaction = transaction;
            if (column.ExecuteScalar() is 0L)
            {
                using var migrate = Command(connection, $"""
                    ALTER TABLE {table} ADD COLUMN chip_rented INTEGER NOT NULL DEFAULT 0 CHECK(chip_rented IN (0, 1))
                    """);
                migrate.Transaction = transaction;
                migrate.ExecuteNonQuery();
            }
        }
    }

    private const string CompetitionColumns = """
        c.id, c.name, c.race_date, c.is_test, c.result_scoring, c.team_scoring,
        rules.limit_minutes, rules.penalty_per_minute, rules.max_overtime_minutes, rules.max_team_control_interval_minutes,
        EXISTS (SELECT 1 FROM team_rogaine_settings team_rules WHERE team_rules.competition_id = c.id),
        EXISTS (SELECT 1 FROM relay_competitions relay WHERE relay.competition_id = c.id)
        """;

    public IReadOnlyList<Competition> GetCompetitions() => Read($"""
        SELECT {CompetitionColumns} FROM competitions c LEFT JOIN rogaine_rules rules ON rules.competition_id = c.id
        WHERE c.is_trashed = 0 ORDER BY c.race_date DESC, c.id DESC
        """, ReadCompetition);

    public IReadOnlyList<Competition> GetRecentCompetitions() => Read($"""
        SELECT {CompetitionColumns} FROM recent_competitions r
        JOIN competitions c ON c.id = r.competition_id
        LEFT JOIN rogaine_rules rules ON rules.competition_id = c.id
        WHERE c.is_trashed = 0
        ORDER BY r.opened_order DESC LIMIT 5
        """, ReadCompetition);

    public void RememberCompetition(long eventId)
    {
        using var connection = Open();
        using var command = Command(connection, """
            INSERT INTO recent_competitions(competition_id, opened_order)
            SELECT $event, (SELECT COALESCE(MAX(opened_order), 0) + 1 FROM recent_competitions)
            WHERE EXISTS(SELECT 1 FROM competitions WHERE id = $event AND is_trashed = 0)
            ON CONFLICT(competition_id) DO UPDATE SET opened_order = excluded.opened_order
            """, ("$event", eventId));
        if (command.ExecuteNonQuery() != 1)
            throw new RegistrationException("Змагання вже немає серед доступних.");
    }

    public bool GetNavigationCollapsed()
    {
        using var connection = Open();
        using var command = Command(connection, "SELECT navigation_collapsed FROM desktop_preferences WHERE id = 1");
        return command.ExecuteScalar() is 1L;
    }

    public void SetNavigationCollapsed(bool collapsed)
    {
        using var connection = Open();
        using var command = Command(connection, """
            INSERT INTO desktop_preferences(id, navigation_collapsed) VALUES (1, $collapsed)
            ON CONFLICT(id) DO UPDATE SET navigation_collapsed = excluded.navigation_collapsed
            """, ("$collapsed", collapsed ? 1 : 0));
        command.ExecuteNonQuery();
    }

    internal string? GetGridLayout(string gridKey)
    {
        using var connection = Open();
        using var command = Command(connection, "SELECT layout FROM grid_layouts WHERE grid_key = $grid", ("$grid", gridKey));
        return command.ExecuteScalar() as string;
    }

    internal void SaveGridLayout(string gridKey, string layout)
    {
        using var connection = Open();
        using var command = Command(connection, """
            INSERT INTO grid_layouts(grid_key, layout) VALUES ($grid, $layout)
            ON CONFLICT(grid_key) DO UPDATE SET layout = excluded.layout
            """, ("$grid", gridKey), ("$layout", layout));
        command.ExecuteNonQuery();
    }

    private static Competition ReadCompetition(SqliteDataReader row) => new(row.GetInt64(0), row.GetString(1),
        DateOnly.ParseExact(row.GetString(2), "yyyy-MM-dd", CultureInfo.InvariantCulture))
    {
        IsTest = row.GetBoolean(3),
        Scoring = ReadScoring(row.GetString(4)),
        TeamScoring = ReadTeamScoring(row.GetString(5)),
        Rogaine = row.IsDBNull(6) ? null : new RogaineRules(row.GetInt32(6), row.GetInt32(7), row.IsDBNull(8) ? null : row.GetInt32(8),
            row.IsDBNull(9) ? null : row.GetInt32(9)),
        IsTeamRogaine = row.GetBoolean(10),
        IsRelay = row.GetBoolean(11)
    };

    public IReadOnlyList<Course> GetCourses(long eventId) => Read(
        """
        SELECT s.id, s.name, s.controls, s.control_names, s.length_meters, s.time_limit_minutes
        FROM course_sequences s JOIN courses c ON c.id = s.id
        WHERE s.competition_id = $event AND c.stage_id = $stage ORDER BY s.name
        """, row => ReadCourse(row, 0), ("$event", eventId), StageParameter(eventId));

    private static Course ReadCourse(SqliteDataReader row, int start)
    {
        var codes = row.GetString(start + 2);
        var names = row.IsDBNull(start + 3) ? null : row.GetString(start + 3);
        if (names is not null && JsonSerializer.Deserialize<string[]>(names)!.SequenceEqual(codes.Split(' ')))
            names = null;
        return new Course(row.GetInt64(start), row.GetString(start + 1), codes)
        {
            ControlNames = names,
            LengthMeters = row.IsDBNull(start + 4) ? null : row.GetDouble(start + 4),
            TimeLimitMinutes = row.IsDBNull(start + 5) ? null : row.GetInt32(start + 5)
        };
    }

    public IReadOnlyList<RaceClass> GetClasses(long eventId) => Read("""
        SELECT c.id, c.name, COALESCE(d.id, 0), COALESCE(d.name, '—'), c.team_category FROM race_classes c
        LEFT JOIN stage_group_courses sc ON sc.class_id = c.id AND sc.stage_id = $stage
        LEFT JOIN courses d ON d.id = sc.course_id
        WHERE c.competition_id = $event ORDER BY c.name
        """, ReadRaceClass, ("$event", eventId), StageParameter(eventId));

    private static RaceClass ReadRaceClass(SqliteDataReader row) => new(row.GetInt64(0), row.GetString(1), row.GetInt64(2), row.GetString(3))
    {
        TeamCategory = (TeamCategory)row.GetInt32(4)
    };

    public long GetParticipantCount(long eventId, long classId)
    {
        using var connection = Open();
        using var command = Command(connection, """
            SELECT COUNT(*) FROM participants WHERE competition_id = $event AND class_id = $class
            """, ("$event", eventId), ("$class", classId));
        return (long)command.ExecuteScalar()!;
    }

    public IReadOnlyList<ParticipantRow> GetParticipants(long eventId) => ReadParticipants(eventId, archived: false);

    internal IReadOnlyList<ParticipantRow> GetArchivedParticipants(long eventId) => ReadParticipants(eventId, archived: true);

    private IReadOnlyList<ParticipantRow> ReadParticipants(long eventId, bool archived) => Read("""
        SELECT p.id, p.family_name, p.given_name, c.name, COALESCE(club.name, ''), COALESCE(p.chip, p.archived_chip), p.chip_rented, p.club_id,
            COALESCE(t.name, rt.name), COALESCE(t.number, rt.team_number), COALESCE(tc.name, rc.name), p.start_number, rm.leg_number
        FROM participants p
        JOIN race_classes c ON c.id = p.class_id
        LEFT JOIN clubs club ON club.id = p.club_id
        LEFT JOIN rogaine_team_members m ON m.competition_id = p.competition_id AND m.participant_id = p.id
        LEFT JOIN rogaine_teams t ON t.competition_id = m.competition_id AND t.id = m.team_id
        LEFT JOIN race_classes tc ON tc.id = t.class_id
        LEFT JOIN relay_members rm ON rm.competition_id = p.competition_id AND rm.participant_id = p.id
        LEFT JOIN relay_teams rt ON rt.competition_id = rm.competition_id AND rt.id = rm.team_id
        LEFT JOIN race_classes rc ON rc.id = rt.class_id
        WHERE p.competition_id = $event AND p.is_archived = $archived ORDER BY p.id
        """, row => new ParticipantRow
        {
            Id = row.GetInt64(0), FamilyName = row.GetString(1), GivenName = row.GetString(2),
            ClassName = row.GetString(3), Club = row.GetString(4),
            Chip = row.IsDBNull(5) ? "" : row.GetInt32(5).ToString(CultureInfo.InvariantCulture),
            IsChipRented = row.GetBoolean(6), ClubId = row.IsDBNull(7) ? null : row.GetInt64(7),
            TeamName = row.IsDBNull(8) ? null : row.GetString(8),
            TeamNumber = row.IsDBNull(9) ? null : row.GetInt32(9),
            TeamClassName = row.IsDBNull(10) ? null : row.GetString(10),
            StartNumber = row.IsDBNull(11) ? "" : row.GetInt32(11).ToString(CultureInfo.InvariantCulture),
            RelayLeg = row.IsDBNull(12) ? null : row.GetInt32(12)
        }, ("$event", eventId), ("$archived", archived));

    public long AddCompetition(string name, DateOnly date, bool isRogaine = false) =>
        AddCompetition(name, date, isRogaine ? CompetitionFormat.Rogaine : CompetitionFormat.Classic);

    public long AddTestCompetition(string name, DateOnly date, bool isRogaine = false) =>
        AddCompetition(name, date, isRogaine ? CompetitionFormat.Rogaine : CompetitionFormat.Classic, isTest: true);

    internal long AddCompetition(string name, DateOnly date, CompetitionFormat format, bool isTest = false)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var eventId = InsertCompetition(connection, name, date, transaction, isTest, format);
        if (isTest)
        {
            var courses = TestCompetitionData.Courses.ToDictionary(course => course.Name,
                course => InsertCourse(connection, eventId, course.Name, ParseControls(course.Controls), transaction, codesOnly: true));
            var groups = TestCompetitionData.Groups.ToDictionary(group => group.Name,
                group => InsertClass(connection, eventId, group.Name, courses[group.Course], transaction));
            var participants = TestCompetitionData.CreateParticipants();
            var ids = SaveParticipants(connection, transaction, eventId, participants, update: false);
            if (format == CompetitionFormat.Relay)
            {
                var stageId = GetStageId(connection, transaction, eventId);
                var relayCourses = courses.Values.ToArray();
                var number = 1;
                foreach (var (groupName, groupId) in groups)
                {
                    WriteRelayGroup(connection, transaction, eventId, stageId, groupId, new TimeOnly(10, 0), relayCourses);
                    var members = participants.Select((row, index) => (row.ClassName, Id: ids[index]))
                        .Where(row => row.ClassName == groupName).Select(row => row.Id);
                    foreach (var roster in members.Chunk(relayCourses.Length))
                    {
                        var teamId = WriteRelayTeam(connection, transaction, eventId, null, number, $"Команда {number}", groupId);
                        for (var index = 0; index < roster.Length; index++)
                            InsertRelayMember(connection, transaction, eventId, teamId, groupId, index + 1, roster[index]);
                        number++;
                    }
                }
            }
        }

        transaction.Commit();
        return eventId;
    }

    private static long InsertCompetition(SqliteConnection connection, string name, DateOnly date,
        SqliteTransaction transaction, bool isTest, CompetitionFormat format)
    {
        name = Required(name, "Введіть назву змагання.");
        using var nextId = Command(connection, "UPDATE competition_id_sequence SET last_id = last_id + 1 WHERE id = 1 RETURNING last_id");
        nextId.Transaction = transaction;
        var eventId = (long)nextId.ExecuteScalar()!;
        using var command = Command(connection, """
            INSERT INTO competitions(id, name, race_date, is_test) VALUES ($event, $name, $date, $isTest);
            INSERT INTO competition_stages(competition_id, stage_number, name, race_date) VALUES ($event, 1, 'Етап 1', $date);
            """, ("$event", eventId), ("$name", name), ("$date", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("$isTest", isTest));
        command.Transaction = transaction;
        command.ExecuteNonQuery();
        if (format is CompetitionFormat.Rogaine or CompetitionFormat.TeamRogaine)
            InsertRogaineRules(connection, transaction, eventId);
        if (format == CompetitionFormat.TeamRogaine)
            InsertTeamRogaineSettings(connection, transaction, eventId);
        if (format == CompetitionFormat.Relay)
        {
            using var relay = Command(connection, "INSERT INTO relay_competitions VALUES ($event)", ("$event", eventId));
            relay.Transaction = transaction;
            relay.ExecuteNonQuery();
        }
        return eventId;
    }

    public long AddCourse(long eventId, string name, string controls) => AddCourse(eventId, name, controls, null);

    internal long AddCourse(long eventId, string name, string controls, CourseTimeLimit? settings)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var id = InsertCourse(connection, eventId, name, ParseControls(controls), transaction, codesOnly: true, timeLimit: settings);
        transaction.Commit();
        return id;
    }

    private long InsertCourse(SqliteConnection connection, long eventId, string name, IReadOnlyList<CourseControl> controls,
        SqliteTransaction transaction, bool codesOnly = false, long? sourceId = null, double? lengthMeters = null,
        CourseTimeLimit? timeLimit = null)
    {
        name = Required(name, "Введіть назву дистанції.");
        var stageId = GetStageId(connection, transaction, eventId);
        if (sourceId is { } source)
            lengthMeters ??= GetMatchingCourseLength(connection, transaction, eventId, source, controls);
        using var command = Command(connection, """
            INSERT INTO courses(competition_id, name, length_meters, stage_id, time_limit_minutes)
            VALUES ($event, $name, $length, $stage, CASE WHEN $useSourceLimit THEN (
                SELECT time_limit_minutes FROM courses WHERE id = $source AND competition_id = $event AND stage_id = $stage
            ) ELSE $limit END)
            ON CONFLICT(stage_id, name) DO NOTHING
            RETURNING id
            """, ("$event", eventId), ("$name", name), ("$length", lengthMeters), ("$stage", stageId),
            ("$useSourceLimit", timeLimit is null && sourceId.HasValue), ("$source", sourceId), ("$limit", timeLimit?.LimitMinutes));
        command.Transaction = transaction;
        var id = (long?)command.ExecuteScalar() ?? throw new RegistrationException("Дистанція з такою назвою вже є.");
        WriteCoursePoints(connection, transaction, eventId, id, controls, sourceId, codesOnly, stageId);
        return id;
    }

    internal long CopyCourse(long eventId, long courseId, string name, string controls, CourseTimeLimit? settings = null)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var id = InsertCourse(connection, eventId, name, ParseControls(controls), transaction,
            codesOnly: true, sourceId: courseId, timeLimit: settings);
        transaction.Commit();
        return id;
    }

    public void UpdateCourse(long eventId, long courseId, string name, string controls) => UpdateCourse(eventId, courseId, name, controls, null);

    internal void UpdateCourse(long eventId, long courseId, string name, string controls, CourseTimeLimit? settings)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        UpdateCourse(connection, eventId, courseId, name, ParseControls(controls), transaction, codesOnly: true, timeLimit: settings);
        transaction.Commit();
        NotifyResultsChanged(eventId);
    }

    private void UpdateCourse(SqliteConnection connection, long eventId, long courseId, string name, IReadOnlyList<CourseControl> controls,
        SqliteTransaction transaction, bool codesOnly = false, double? lengthMeters = null, CourseTimeLimit? timeLimit = null)
    {
        name = Required(name, "Введіть назву дистанції.");
        var stageId = GetStageId(connection, transaction, eventId);
        lengthMeters ??= GetMatchingCourseLength(connection, transaction, eventId, courseId, controls);
        using var command = Command(connection, """
            UPDATE courses SET name = $name, length_meters = $length,
                time_limit_minutes = CASE WHEN $updateLimit THEN $limit ELSE time_limit_minutes END
            WHERE competition_id = $event AND id = $course AND stage_id = $stage
            """, ("$event", eventId), ("$course", courseId), ("$name", name), ("$length", lengthMeters), ("$stage", stageId),
            ("$updateLimit", timeLimit is not null), ("$limit", timeLimit?.LimitMinutes));
        command.Transaction = transaction;
        try
        {
            if (command.ExecuteNonQuery() == 0)
                throw new RegistrationException("Дистанції немає в цьому змаганні.");
        }
        catch (SqliteException error) when (error.SqliteExtendedErrorCode == UniqueConstraint)
        {
            throw new RegistrationException("Дистанція з такою назвою вже є.");
        }
        WriteCoursePoints(connection, transaction, eventId, courseId, controls, courseId, codesOnly, stageId);
    }

    public long AddClass(long eventId, string name, long courseId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var id = InsertClass(connection, eventId, name, courseId, transaction);
        transaction.Commit();
        return id;
    }

    private long InsertClass(SqliteConnection connection, long eventId, string name, long courseId,
        SqliteTransaction transaction)
    {
        name = Required(name, "Введіть назву групи.");
        using var command = Command(connection, """
            INSERT INTO race_classes(competition_id, name) VALUES ($event, $name)
            ON CONFLICT(competition_id, name) DO NOTHING
            RETURNING id
            """, ("$event", eventId), ("$name", name));
        command.Transaction = transaction;
        if (command.ExecuteScalar() is not long classId)
            throw new RegistrationException("Група з такою назвою вже є.");
        AssignStageCourse(connection, transaction, eventId, GetStageId(connection, transaction, eventId), classId, courseId);
        return classId;
    }

    public void UpdateClass(long eventId, long classId, string name, long courseId) =>
        UpdateClass(eventId, classId, name, courseId, teamCategory: null);

    internal void UpdateClass(long eventId, long classId, string name, long? courseId, TeamCategory? teamCategory,
        (string RuleId, string CategoryId)? assignment = null)
    {
        name = Required(name, "Введіть назву групи.");
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, """
            UPDATE race_classes SET name = $name, team_category = COALESCE($category, team_category)
            WHERE competition_id = $event AND id = $class
            """, ("$event", eventId), ("$class", classId), ("$name", name), ("$category", (int?)teamCategory));
        command.Transaction = transaction;
        try
        {
            if (command.ExecuteNonQuery() == 0)
                throw new RegistrationException("Група й дистанція мають належати до цього змагання.");
        }
        catch (SqliteException error) when (error.SqliteExtendedErrorCode == UniqueConstraint)
        {
            throw new RegistrationException("Група з такою назвою вже є.");
        }
        if (courseId is long selectedCourse)
            AssignStageCourse(connection, transaction, eventId, GetStageId(connection, transaction, eventId), classId, selectedCourse);
        if (assignment is { } category)
            WriteScoringCategory(connection, transaction, eventId, classId, category);
        transaction.Commit();
        NotifyResultsChanged(eventId);
    }

    private static void AssignStageCourse(SqliteConnection connection, SqliteTransaction transaction, long eventId, long stageId, long classId, long courseId)
    {
        using var assign = Command(connection, """
            INSERT INTO stage_group_courses(competition_id, stage_id, class_id, course_id)
            SELECT $event, $stage, $class, id FROM courses WHERE id = $course AND competition_id = $event AND stage_id = $stage
            ON CONFLICT(stage_id, class_id) DO UPDATE SET course_id = excluded.course_id
            """, ("$event", eventId), ("$stage", stageId), ("$class", classId), ("$course", courseId));
        assign.Transaction = transaction;
        if (assign.ExecuteNonQuery() != 1)
            throw new RegistrationException("Виберіть дистанцію цього етапу.");
    }

    public void AddParticipants(long eventId, IReadOnlyList<ParticipantRow> rows) =>
        SaveParticipants(eventId, rows, update: false);

    public void UpdateParticipant(long eventId, ParticipantRow row) =>
        SaveParticipants(eventId, [row], update: true);

    internal void SetParticipantChipRental(long eventId, long participantId, bool isChipRented)
    {
        using var connection = Open();
        using var command = Command(connection, """
            UPDATE participants SET chip_rented = $rented WHERE competition_id = $event AND id = $participant AND is_archived = 0
            """, ("$rented", isChipRented), ("$event", eventId), ("$participant", participantId));
        if (command.ExecuteNonQuery() != 1)
            throw new RegistrationException("Учасника вже немає в цьому змаганні.");
    }

    public void ValidateParticipants(long eventId, IReadOnlyList<ParticipantRow> rows)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        ValidateRows(connection, transaction, eventId, rows);
        transaction.Commit();
    }

    private void SaveParticipants(long eventId, IReadOnlyList<ParticipantRow> rows, bool update)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        SaveParticipants(connection, transaction, eventId, rows, update);
        transaction.Commit();
        NotifyResultsChanged(eventId);
    }

    private static long[] SaveParticipants(SqliteConnection connection, SqliteTransaction transaction,
        long eventId, IReadOnlyList<ParticipantRow> rows, bool update, long[]? classIds = null)
    {
        if (rows.Count == 0)
            throw new RegistrationException("Додайте хоча б одного учасника.");

        classIds ??= ValidateRows(connection, transaction, eventId, rows, editingParticipantId: update ? rows[0].Id : 0);
        if (rows.Any(row => row.Error.Length > 0))
            throw new RegistrationException(rows.Count == 1 ? rows[0].Error : "Виправте помилки перед збереженням.");
        if (update)
        {
            using var relay = Command(connection, """
                SELECT t.class_id FROM relay_members m JOIN relay_teams t ON t.competition_id = m.competition_id AND t.id = m.team_id
                WHERE m.competition_id = $event AND m.participant_id = $participant
                """, ("$event", eventId), ("$participant", rows[0].Id));
            relay.Transaction = transaction;
            if (relay.ExecuteScalar() is long group && group != classIds[0])
                throw new RegistrationException("Щоб змінити групу учасника, спочатку звільніть його етап у команді.");
        }

        var ids = new long[rows.Count];
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            var sql = update
                ? """
                  UPDATE participants SET class_id = $class, family_name = $family,
                      given_name = $given, club_id = $club, chip = $chip, chip_rented = $rented, start_number = $startNumber
                  WHERE competition_id = $event AND id = $id AND is_archived = 0 RETURNING id
                  """
                : """
                  INSERT INTO participants(competition_id, class_id, family_name, given_name, club_id, chip, chip_rented, start_number)
                  VALUES ($event, $class, $family, $given, $club, $chip, $rented, $startNumber) RETURNING id
                  """;
            using var command = Command(connection, sql,
                ("$event", eventId), ("$class", classIds[index]),
                ("$family", Clean(row.FamilyName)), ("$given", Clean(row.GivenName)),
                ("$club", ResolveParticipantClub(connection, transaction, eventId, row)), ("$chip", ParseChip(row.Chip)),
                ("$rented", row.IsChipRented), ("$startNumber", ParsePositiveNumber(row.StartNumber)));
            command.Transaction = transaction;
            if (update)
                command.Parameters.AddWithValue("$id", row.Id);
            ids[index] = (long?)command.ExecuteScalar() ?? throw new RegistrationException("Учасника вже немає в цьому змаганні.");
        }
        return ids;
    }

    private static Dictionary<string, long> ReadParticipantClasses(SqliteConnection connection, SqliteTransaction transaction, long eventId)
    {
        var classes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        using (var query = Command(connection, "SELECT name, id FROM race_classes WHERE competition_id = $event",
                   ("$event", eventId)))
        {
            query.Transaction = transaction;
            using var reader = query.ExecuteReader();
            while (reader.Read())
                classes.Add(reader.GetString(0), reader.GetInt64(1));
        }

        return classes;
    }

    private static long[] ValidateRows(SqliteConnection connection, SqliteTransaction transaction, long eventId,
        IReadOnlyList<ParticipantRow> rows, IReadOnlyDictionary<string, long>? classes = null,
        IReadOnlyList<long?>? teamClasses = null, long editingParticipantId = 0)
    {
        classes ??= ReadParticipantClasses(connection, transaction, eventId);
        var classIds = new long[rows.Count];
        var usedChips = new Dictionary<int, long>();
        using (var query = Command(connection,
                   "SELECT chip, id FROM participants WHERE competition_id = $event AND chip IS NOT NULL",
                   ("$event", eventId)))
        {
            query.Transaction = transaction;
            using var reader = query.ExecuteReader();
            while (reader.Read())
                usedChips.Add(reader.GetInt32(0), reader.GetInt64(1));
        }

        var duplicateChips = rows.Select(row => ParseChip(row.Chip)).OfType<int>()
            .GroupBy(chip => chip).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
        var teamCompetition = rows.Any(row => !string.IsNullOrWhiteSpace(row.StartNumber)) &&
            ReadResultsCompetition(connection, transaction, eventId)?.HasTeams == true;
        var startNumbers = rows.Select(row => ParsePositiveNumber(row.StartNumber)).ToArray();
        var duplicateStartNumbers = startNumbers.OfType<int>().GroupBy(number => number)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
        var usedStartNumbers = !teamCompetition && startNumbers.Any(number => number.HasValue)
            ? ReadUsedStartNumbers(connection, transaction, eventId, editingParticipantId) : [];
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            var errors = new List<string>();
            if (string.IsNullOrWhiteSpace(row.FamilyName))
                errors.Add("Вкажіть прізвище");
            if (string.IsNullOrWhiteSpace(row.GivenName))
                errors.Add("Вкажіть ім’я");
            classIds[index] = teamClasses?[index] ?? classes.GetValueOrDefault(Clean(row.ClassName));
            if (classIds[index] == 0)
                errors.Add("Виберіть наявну групу");
            if (row.InvalidRentalValue)
                errors.Add("«Оренда» приймає 1 або 0. Значення можна виправити прапорцем");
            if (!string.IsNullOrWhiteSpace(row.StartNumber))
            {
                if (teamCompetition)
                    errors.Add("У командному рогейні номер призначається команді");
                else if (startNumbers[index] is not int startNumber)
                    errors.Add("Стартовий номер має бути цілим додатним числом");
                else if (duplicateStartNumbers.Contains(startNumber))
                    errors.Add($"Стартовий номер {startNumber} повторюється у вставлених рядках");
                else if (usedStartNumbers.Contains(startNumber))
                    errors.Add($"Стартовий номер {startNumber} уже призначено іншому учаснику");
            }

            var chip = ParseChip(row.Chip);
            if (chip is null && !string.IsNullOrWhiteSpace(row.Chip))
                errors.Add("Номер чипа має бути цілим додатним числом");
            if (chip is int number)
            {
                if (duplicateChips.Contains(number))
                    errors.Add("Чип повторюється у вставлених рядках");
                if (usedChips.TryGetValue(number, out var owner) && owner != row.Id)
                    errors.Add("Чип уже призначено іншому учаснику");
            }

            row.Error = string.Join(". ", errors);
        }

        return classIds;
    }

    private static HashSet<int> ReadUsedStartNumbers(SqliteConnection connection, SqliteTransaction transaction,
        long eventId, long editingParticipantId)
    {
        using var query = Command(connection, """
            SELECT start_number FROM participants
            WHERE competition_id = $event AND id <> $participant AND start_number IS NOT NULL
            """, ("$event", eventId), ("$participant", editingParticipantId));
        query.Transaction = transaction;
        using var reader = query.ExecuteReader();
        var numbers = new HashSet<int>();
        while (reader.Read())
            numbers.Add(reader.GetInt32(0));
        return numbers;
    }

    internal static int? ParseChip(string? value) => ParsePositiveNumber(value);

    internal static int? ParsePositiveNumber(string? value) =>
        int.TryParse(value?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
            ? number : null;

    private static string Clean(string? value) => value?.Trim() ?? "";

    private static CourseControl[] ParseControls(string controls)
    {
        var codes = controls.Split([' ', '\t', '\n', '\r', ',', ';'], StringSplitOptions.RemoveEmptyEntries);
        return codes.Select(text =>
        {
            var code = CourseControl.ParseCode(text) ?? throw new RegistrationException("Кожен код КП має бути цілим додатним числом.");
            return new CourseControl(CourseControl.FormatCode(code), code);
        }).ToArray();
    }

    private static string Required(string value, string message) =>
        !string.IsNullOrWhiteSpace(value) ? value.Trim() : throw new RegistrationException(message);

    private IReadOnlyList<T> Read<T>(string sql, Func<SqliteDataReader, T> map,
        params (string, object?)[] parameters)
    {
        using var connection = Open();
        using var command = Command(connection, sql, parameters);
        using var reader = command.ExecuteReader();
        var result = new List<T>();
        while (reader.Read())
            result.Add(map(reader));
        return result;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            connection.CreateCollation("UNICODE_NOCASE", StringComparer.OrdinalIgnoreCase.Compare);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, params (string, object?)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
}
