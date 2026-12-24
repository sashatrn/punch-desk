using System.Globalization;

namespace PunchDesk.Data;

internal sealed record StartProtocolEntry(long ParticipantId, long GroupId, string Group, long CourseId,
    long? FirstControlId, int? FirstControlCode, string FamilyName, string GivenName, string Club, TimeOnly? Time)
{
    public string CourseName { get; init; } = "";
    public double? CourseLengthMeters { get; init; }
    public int? Chip { get; init; }
    public int? StartNumber { get; init; }
    public string Participant => $"{FamilyName} {GivenName}";
    public string TimeLabel => EditableTimeLabel ?? "—";
    public string? EditableTimeLabel => Time.HasValue ? StartDraw.FormatTime(Time.Value) : null;
}

internal sealed record StartProtocol(long EventId, int ParallelLimit, bool SeparateSharedFirstControl,
    IReadOnlyList<long> GroupPriority, IReadOnlyDictionary<long, int> GroupMinimumIntervals,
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

    internal static Dictionary<long, int> PriorityPositions(IReadOnlyList<long> groupPriority) =>
        groupPriority.Distinct().Select((id, index) => (id, index)).ToDictionary(item => item.id, item => item.index);

    internal static StartAssignment[] Generate(StartProtocol protocol, HashSet<long> groups, TimeOnly firstStart,
        int intervalSeconds, int? slotSeconds, int parallelLimit, Random random, bool separateSharedFirstControl = true,
        bool compact = false, IReadOnlyList<long>? groupPriority = null)
    {
        if (intervalSeconds is <= 0 or >= SecondsPerDay || parallelLimit <= 0)
            throw new RegistrationException("Вкажіть додатний інтервал і ліміт одночасних стартів.");
        if ((compact && slotSeconds is null) || slotSeconds is <= 0 or >= SecondsPerDay)
            throw new RegistrationException("Вкажіть додатний крок сітки.");
        if (!compact && slotSeconds is { } step && intervalSeconds % step != 0)
            throw new RegistrationException("Інтервал у групі має бути кратним кроку сітки.");

        var priority = PriorityPositions(groupPriority ?? protocol.GroupPriority);
        var selected = protocol.Entries.Where(entry => groups.Contains(entry.GroupId)).GroupBy(entry => entry.GroupId)
            .OrderBy(group => priority.GetValueOrDefault(group.Key, int.MaxValue))
            .ThenByDescending(group => group.Count()).ThenBy(group => group.Key).ToArray();
        if (selected.Length == 0 || selected.Length != groups.Count || slotSeconds is null && groups.Count != 1)
            throw new RegistrationException("Виберіть групи з учасниками.");

        var occupied = protocol.Entries.Where(entry => entry.Time.HasValue && !groups.Contains(entry.GroupId))
            .GroupBy(entry => Seconds(entry.Time!.Value)).ToDictionary(group => group.Key, group => group.ToList());
        var assignments = new List<StartAssignment>();
        var orderedGroups = selected.Select(group => group.ToArray()).ToArray();
        foreach (var entries in orderedGroups)
            random.Shuffle(entries);

        if (compact && slotSeconds is { } slotSize)
            PlaceCompact(slotSize);
        else
            PlaceFixed();

        return assignments.OrderBy(assignment => assignment.Time).ToArray();

        void PlaceFixed()
        {
            foreach (var entries in orderedGroups)
            {
                var span = (entries.Length - 1L) * intervalSeconds;
                var first = Seconds(firstStart);
                var latest = SecondsPerDay - 1 - span;
                if (slotSeconds is { } slot)
                {
                    while (first <= latest && !Fits(entries[0], first, entries.Length))
                        first += slot;
                }
                if (first > latest)
                    throw NoTimeLeft(entries[0]);

                for (var i = 0; i < entries.Length; i++)
                    Assign(entries[i], first + i * intervalSeconds);
            }
        }

        void PlaceCompact(int slot)
        {
            var pending = orderedGroups.Select(entries => new PendingGroup(entries)).ToList();
            for (var time = Seconds(firstStart); time < SecondsPerDay && pending.Count > 0; time += slot)
            {
                if (occupied.TryGetValue(time, out var starters) && starters.Count >= parallelLimit)
                    continue;

                // Give each group an early first start in priority order, then keep longer queues moving.
                var ready = pending.Where(group => group.ReadyAt <= time).OrderBy(group => group.HasStarted)
                    .ThenByDescending(group => group.HasStarted ? group.Remaining : 0).ToArray();
                foreach (var group in ready)
                {
                    if (!CanStart(group.Next, time))
                        continue;
                    Assign(group.Next, time);
                    group.Advance(time + intervalSeconds);
                    if (group.Remaining == 0)
                        pending.Remove(group);
                }
            }
            if (pending.Count > 0)
                throw NoTimeLeft(pending[0].Next);
        }

        void Assign(StartProtocolEntry entry, int time)
        {
            assignments.Add(new StartAssignment(entry.ParticipantId, Time(time)));
            if (!occupied.TryGetValue(time, out var row))
                occupied.Add(time, row = []);
            row.Add(entry);
        }

        bool CanStart(StartProtocolEntry entry, int time) =>
            !occupied.TryGetValue(time, out var starters) || (starters.Count < parallelLimit &&
                (!separateSharedFirstControl || !starters.Any(other => SameOpening(entry, other))));

        bool Fits(StartProtocolEntry entry, int start, int count)
        {
            for (var i = 0; i < count; i++)
            {
                if (!CanStart(entry, start + i * intervalSeconds))
                    return false;
            }
            return true;
        }
    }

    internal static IReadOnlyList<string> FindConflicts(StartProtocol protocol, IReadOnlyList<StartAssignment> assignments,
        int parallelLimit, bool separateSharedFirstControl = true, int? minimumGroupIntervalSeconds = null,
        IReadOnlySet<long>? redrawnGroups = null)
    {
        var proposed = assignments.ToDictionary(assignment => assignment.ParticipantId, assignment => assignment.Time);
        var schedule = protocol.Entries
            .Where(entry => redrawnGroups?.Contains(entry.GroupId) != true || proposed.ContainsKey(entry.ParticipantId))
            .Select(entry => proposed.TryGetValue(entry.ParticipantId, out var time) ? entry with { Time = time } : entry)
            .Where(entry => entry.Time.HasValue).ToArray();
        var byTime = schedule.GroupBy(entry => entry.Time!.Value).OrderBy(group => group.Key);
        var conflicts = new List<string>();
        foreach (var slot in byTime)
        {
            var time = FormatTime(slot.Key);
            if (slot.Count() > parallelLimit)
                conflicts.Add($"{time} — стартують {slot.Count()}, ліміт {parallelLimit}.");

            foreach (var group in slot.GroupBy(entry => entry.GroupId).Where(group => group.Count() > 1))
                conflicts.Add($"{time} — одночасний старт у групі «{group.First().Group}».");

            if (!separateSharedFirstControl)
                continue;

            foreach (var first in slot.Where(entry => entry.FirstControlId.HasValue).GroupBy(entry => entry.FirstControlId))
            {
                var groups = first.DistinctBy(entry => entry.GroupId).ToArray();
                if (groups.Length > 1)
                    conflicts.Add($"{time} — спільний перший КП {groups[0].FirstControlCode} у груп «{string.Join("», «", groups.Select(entry => entry.Group))}».");
            }

            foreach (var course in slot.Where(entry => !entry.FirstControlId.HasValue).GroupBy(entry => entry.CourseId))
            {
                var groups = course.DistinctBy(entry => entry.GroupId).ToArray();
                if (groups.Length > 1)
                    conflicts.Add($"{time} — спільна дистанція у груп «{string.Join("», «", groups.Select(entry => entry.Group))}».");
            }
        }

        foreach (var group in schedule.GroupBy(entry => entry.GroupId))
        {
            var minimum = group.Any(entry => proposed.ContainsKey(entry.ParticipantId))
                ? minimumGroupIntervalSeconds.GetValueOrDefault()
                : protocol.GroupMinimumIntervals.GetValueOrDefault(group.Key);
            if (minimum == 0)
                continue;

            var times = group.Select(entry => entry.Time!.Value).Order().ToArray();
            if (times.Zip(times.Skip(1)).Any(pair => (pair.Second - pair.First).TotalSeconds < minimum))
                conflicts.Add($"«{group.First().Group}» — між стартами має бути щонайменше {Time(minimum):HH:mm:ss}.");
        }

        return conflicts;
    }

    private static RegistrationException NoTimeLeft(StartProtocolEntry entry) =>
        new($"Для групи «{entry.Group}» немає місця до кінця дня. Змініть параметри старту.");

    private sealed class PendingGroup(StartProtocolEntry[] entries)
    {
        private int _index;

        internal StartProtocolEntry Next => entries[_index];
        internal int Remaining => entries.Length - _index;
        internal bool HasStarted => _index > 0;
        internal int ReadyAt { get; private set; }

        internal void Advance(int readyAt)
        {
            _index++;
            ReadyAt = readyAt;
        }
    }

    private static bool SameOpening(StartProtocolEntry first, StartProtocolEntry second) => first.CourseId == second.CourseId ||
        (first.FirstControlId.HasValue && first.FirstControlId == second.FirstControlId);
}
