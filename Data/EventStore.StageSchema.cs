using Microsoft.Data.Sqlite;

namespace PunchDesk.Data;

public sealed partial class EventStore
{
    private static void UpgradeStageBindings(SqliteConnection connection)
    {
        using var oldSchema = Command(connection, "SELECT COUNT(*) FROM pragma_table_info('race_classes') WHERE name = 'course_id'");
        if (oldSchema.ExecuteScalar() is not 1L)
            return;

        // Rebuild tables with stage-scoped keys. The upgrade runs with foreign keys disabled
        // so replacing a parent table cannot cascade into existing registration and punch data.
        using (var disable = Command(connection, "PRAGMA foreign_keys = OFF"))
            disable.ExecuteNonQuery();
        try
        {
            using var transaction = connection.BeginTransaction();
            oldSchema.Transaction = transaction;
            if (oldSchema.ExecuteScalar() is 1L)
                RebuildStageBindings(connection, transaction);
            transaction.Commit();
        }
        finally
        {
            using var enable = Command(connection, "PRAGMA foreign_keys = ON");
            enable.ExecuteNonQuery();
        }
    }

    private static void RebuildStageBindings(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = Command(connection, """
            DROP VIEW IF EXISTS course_sequences;
            CREATE UNIQUE INDEX IF NOT EXISTS stage_by_competition_and_id ON competition_stages(competition_id, id);
            CREATE TABLE courses_stage_upgrade (
                id INTEGER PRIMARY KEY, competition_id INTEGER NOT NULL REFERENCES competitions(id),
                name TEXT NOT NULL COLLATE UNICODE_NOCASE, length_meters REAL CHECK(length_meters >= 0),
                stage_id INTEGER NOT NULL, rogaine_limit_minutes INTEGER CHECK(rogaine_limit_minutes BETWEEN 1 AND 10080),
                FOREIGN KEY(competition_id, stage_id) REFERENCES competition_stages(competition_id, id),
                UNIQUE(stage_id, name), UNIQUE(competition_id, id), UNIQUE(stage_id, id)
            );
            INSERT INTO courses_stage_upgrade SELECT id, competition_id, name, length_meters, stage_id, rogaine_limit_minutes FROM courses;

            CREATE TABLE stage_group_courses (
                competition_id INTEGER NOT NULL, stage_id INTEGER NOT NULL, class_id INTEGER NOT NULL, course_id INTEGER NOT NULL,
                PRIMARY KEY(stage_id, class_id),
                FOREIGN KEY(competition_id, stage_id) REFERENCES competition_stages(competition_id, id) ON DELETE CASCADE,
                FOREIGN KEY(competition_id, class_id) REFERENCES race_classes(competition_id, id) ON DELETE CASCADE,
                FOREIGN KEY(stage_id, course_id) REFERENCES courses(stage_id, id)
            );
            INSERT INTO stage_group_courses SELECT g.competition_id, c.stage_id, g.id, c.id
                FROM race_classes g JOIN courses c ON c.competition_id = g.competition_id AND c.id = g.course_id;
            CREATE TABLE race_classes_stage_upgrade (
                id INTEGER PRIMARY KEY, competition_id INTEGER NOT NULL REFERENCES competitions(id),
                name TEXT NOT NULL COLLATE UNICODE_NOCASE, team_category INTEGER NOT NULL DEFAULT 0 CHECK(team_category BETWEEN 0 AND 6),
                UNIQUE(competition_id, name), UNIQUE(competition_id, id)
            );
            INSERT INTO race_classes_stage_upgrade SELECT id, competition_id, name, team_category FROM race_classes;
            DROP TABLE race_classes;
            ALTER TABLE race_classes_stage_upgrade RENAME TO race_classes;
            DROP TABLE courses;
            ALTER TABLE courses_stage_upgrade RENAME TO courses;

            CREATE TABLE participant_starts_stage_upgrade (
                participant_id INTEGER NOT NULL REFERENCES participants(id) ON DELETE CASCADE,
                start_second INTEGER NOT NULL CHECK(start_second >= 0 AND start_second < 86400),
                stage_id INTEGER NOT NULL REFERENCES competition_stages(id) ON DELETE CASCADE,
                PRIMARY KEY(stage_id, participant_id)
            );
            INSERT INTO participant_starts_stage_upgrade SELECT participant_id, start_second, stage_id FROM participant_starts;
            DROP TABLE participant_starts;
            ALTER TABLE participant_starts_stage_upgrade RENAME TO participant_starts;

            CREATE TABLE start_protocol_preferences_stage_upgrade (
                competition_id INTEGER NOT NULL REFERENCES competitions(id) ON DELETE CASCADE,
                parallel_limit INTEGER NOT NULL CHECK(parallel_limit > 0),
                separate_shared_first_control INTEGER NOT NULL DEFAULT 1 CHECK(separate_shared_first_control IN (0, 1)),
                stage_id INTEGER PRIMARY KEY,
                FOREIGN KEY(competition_id, stage_id) REFERENCES competition_stages(competition_id, id) ON DELETE CASCADE
            );
            INSERT INTO start_protocol_preferences_stage_upgrade SELECT competition_id, parallel_limit, separate_shared_first_control, stage_id FROM start_protocol_preferences;
            DROP TABLE start_protocol_preferences;
            ALTER TABLE start_protocol_preferences_stage_upgrade RENAME TO start_protocol_preferences;

            CREATE TABLE start_group_priorities_stage_upgrade (
                competition_id INTEGER NOT NULL, class_id INTEGER NOT NULL, position INTEGER NOT NULL CHECK(position >= 0), stage_id INTEGER NOT NULL,
                PRIMARY KEY(stage_id, position), UNIQUE(stage_id, class_id),
                FOREIGN KEY(competition_id, stage_id) REFERENCES competition_stages(competition_id, id) ON DELETE CASCADE,
                FOREIGN KEY(competition_id, class_id) REFERENCES race_classes(competition_id, id) ON DELETE CASCADE
            );
            INSERT INTO start_group_priorities_stage_upgrade SELECT competition_id, class_id, position, stage_id FROM start_group_priorities;
            DROP TABLE start_group_priorities;
            ALTER TABLE start_group_priorities_stage_upgrade RENAME TO start_group_priorities;

            CREATE TABLE start_group_minimum_intervals_stage_upgrade (
                competition_id INTEGER NOT NULL, class_id INTEGER NOT NULL,
                minimum_seconds INTEGER NOT NULL CHECK(minimum_seconds > 0 AND minimum_seconds < 86400), stage_id INTEGER NOT NULL,
                PRIMARY KEY(stage_id, class_id),
                FOREIGN KEY(competition_id, stage_id) REFERENCES competition_stages(competition_id, id) ON DELETE CASCADE,
                FOREIGN KEY(competition_id, class_id) REFERENCES race_classes(competition_id, id) ON DELETE CASCADE
            );
            INSERT INTO start_group_minimum_intervals_stage_upgrade SELECT competition_id, class_id, minimum_seconds, stage_id FROM start_group_minimum_intervals;
            DROP TABLE start_group_minimum_intervals;
            ALTER TABLE start_group_minimum_intervals_stage_upgrade RENAME TO start_group_minimum_intervals;
            CREATE INDEX card_readouts_by_stage ON card_readouts(stage_id, received_at DESC, id DESC);
            """);
        command.Transaction = transaction;
        command.ExecuteNonQuery();

        InitializeControlPoints(connection, transaction);
        using var check = Command(connection, "PRAGMA foreign_key_check");
        check.Transaction = transaction;
        using var violations = check.ExecuteReader();
        if (violations.Read())
            throw new RegistrationException($"Не вдалося перенести дані етапів у таблиці «{violations.GetString(0)}».");
    }
}
