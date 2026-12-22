using System.Globalization;

namespace PunchDesk.Data;

internal sealed record StartProtocolEntry(long ParticipantId, long GroupId, string Group, long CourseId,
    long? FirstControlId, int? FirstControlCode, string Participant, string Club, TimeOnly? Time)
{
    public string TimeLabel => Time.HasValue ? StartDraw.FormatTime(Time.Value) : "—";
}

internal sealed record StartProtocol(long EventId, int ParallelLimit, bool SeparateSharedFirstControl,
    IReadOnlyList<StartProtocolEntry> Entries);

internal sealed record StartAssignment(long ParticipantId, TimeOnly Time);

internal static class StartDraw
{
    internal const int SecondsPerDay = 24 * 60 * 60;

    private static readonly string[] TimeFormats = ["H:mm", "HH:mm", "H:mm:ss", "HH:mm:ss"];

    internal static bool TryParseTime(string? text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text?.Trim(), TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    internal static string FormatTime(TimeOnly time) =>
        time.ToString(time.Second == 0 ? "HH:mm" : "HH:mm:ss", CultureInfo.InvariantCulture);

    internal static int Seconds(TimeOnly time) => (int)(time.Ticks / TimeSpan.TicksPerSecond);

    internal static TimeOnly Time(int seconds) => new(seconds * TimeSpan.TicksPerSecond);

    internal static StartAssignment[] Generate(StartProtocol protocol, HashSet<long> groups, TimeOnly firstStart,
        int intervalSeconds, int? slotSeconds, int parallelLimit, Random random, bool separateSharedFirstControl = true)
    {
        if (intervalSeconds is <= 0 or >= SecondsPerDay || parallelLimit <= 0)
            throw new RegistrationException("Вкажіть додатний інтервал і ліміт одночасних стартів.");
        if (slotSeconds is { } step && (step <= 0 || intervalSeconds % step != 0))
            throw new RegistrationException("Інтервал у групі має бути кратним кроку сітки.");

        var selected = protocol.Entries.Where(entry => groups.Contains(entry.GroupId)).GroupBy(entry => entry.GroupId)
            .OrderByDescending(group => group.Count()).ThenBy(group => group.Key).ToArray();
        if (selected.Length == 0 || selected.Length != groups.Count || slotSeconds is null && groups.Count != 1)
            throw new RegistrationException("Виберіть групи з учасниками.");

        var occupied = protocol.Entries.Where(entry => entry.Time.HasValue && !groups.Contains(entry.GroupId))
            .GroupBy(entry => Seconds(entry.Time!.Value)).ToDictionary(group => group.Key, group => group.ToList());
        var assignments = new List<StartAssignment>();
        foreach (var group in selected)
        {
            var entries = group.ToArray();
            random.Shuffle(entries);
            var span = (entries.Length - 1L) * intervalSeconds;
            var first = Seconds(firstStart);
            var latest = SecondsPerDay - 1 - span;
            if (slotSeconds is { } slot)
            {
                while (first <= latest && !Fits(entries[0], first, entries.Length))
                    first += slot;
            }
            if (first > latest)
                throw new RegistrationException($"Для групи «{entries[0].Group}» немає місця до кінця дня. Змініть параметри старту.");

            for (var i = 0; i < entries.Length; i++)
            {
                var time = first + i * intervalSeconds;
                assignments.Add(new StartAssignment(entries[i].ParticipantId, Time(time)));
                if (!occupied.TryGetValue(time, out var row))
                    occupied.Add(time, row = []);
                row.Add(entries[i]);
            }
        }

        return assignments.OrderBy(assignment => assignment.Time).ToArray();

        bool Fits(StartProtocolEntry entry, int start, int count)
        {
            for (var i = 0; i < count; i++)
            {
                if (occupied.TryGetValue(start + i * intervalSeconds, out var starters) &&
                    (starters.Count >= parallelLimit || (separateSharedFirstControl && starters.Any(other => SameOpening(entry, other)))))
                    return false;
            }
            return true;
        }
    }

    internal static IReadOnlyList<string> FindConflicts(StartProtocol protocol, IReadOnlyList<StartAssignment> assignments,
        int parallelLimit, bool separateSharedFirstControl = true)
    {
        var proposed = assignments.ToDictionary(assignment => assignment.ParticipantId, assignment => assignment.Time);
        var byTime = protocol.Entries.Select(entry => (Entry: entry, Time: proposed.TryGetValue(entry.ParticipantId, out var time) ? time : entry.Time))
            .Where(row => row.Time.HasValue).GroupBy(row => row.Time!.Value).OrderBy(group => group.Key);
        var conflicts = new List<string>();
        foreach (var slot in byTime)
        {
            if (!slot.Any(row => proposed.ContainsKey(row.Entry.ParticipantId)))
                continue;

            var time = FormatTime(slot.Key);
            if (slot.Count() > parallelLimit)
                conflicts.Add($"{time} — стартують {slot.Count()}, ліміт {parallelLimit}.");

            foreach (var group in slot.GroupBy(row => row.Entry.GroupId).Where(group => group.Count() > 1))
            {
                if (group.Any(row => proposed.ContainsKey(row.Entry.ParticipantId)))
                    conflicts.Add($"{time} — одночасний старт у групі «{group.First().Entry.Group}».");
            }

            if (!separateSharedFirstControl)
                continue;

            foreach (var first in slot.Where(row => row.Entry.FirstControlId.HasValue).GroupBy(row => row.Entry.FirstControlId))
            {
                var groups = first.Select(row => row.Entry).DistinctBy(entry => entry.GroupId).ToArray();
                if (groups.Length > 1 && first.Any(row => proposed.ContainsKey(row.Entry.ParticipantId)))
                    conflicts.Add($"{time} — спільний перший КП {groups[0].FirstControlCode} у груп «{string.Join("», «", groups.Select(entry => entry.Group))}».");
            }

            foreach (var course in slot.Where(row => !row.Entry.FirstControlId.HasValue).GroupBy(row => row.Entry.CourseId))
            {
                var groups = course.Select(row => row.Entry).DistinctBy(entry => entry.GroupId).ToArray();
                if (groups.Length > 1 && course.Any(row => proposed.ContainsKey(row.Entry.ParticipantId)))
                    conflicts.Add($"{time} — спільна дистанція у груп «{string.Join("», «", groups.Select(entry => entry.Group))}».");
            }
        }
        return conflicts;
    }

    private static bool SameOpening(StartProtocolEntry first, StartProtocolEntry second) => first.CourseId == second.CourseId ||
        (first.FirstControlId.HasValue && first.FirstControlId == second.FirstControlId);
}
