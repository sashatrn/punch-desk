using System.Globalization;

namespace PunchDesk.Data;

internal sealed record SimulationSample(int Chip, int[] Controls, bool UseUnregisteredChip = false, int? TimeLimitMinutes = null,
    DateTimeOffset? SharedStart = null, int? TeamVariation = null, (DateTimeOffset Start, DateTimeOffset Finish)? RelayWindow = null)
{
    public CardReadoutInput CreateReadout(DateTimeOffset receivedAt, int sequence, RogaineRules? rogaine = null)
    {
        if (RelayWindow is { } relay)
        {
            var intervals = (relay.Finish - relay.Start).Ticks / (Controls.Length + 1);
            return new CardReadoutInput(Chip, receivedAt, null, relay.Finish,
                Controls.Select((code, index) => new CardPunch(code, relay.Start.AddTicks(intervals * (index + 1)))).ToArray());
        }
        if (rogaine is not null)
            return CreateRogaineReadout(receivedAt, sequence, rogaine.WithCourseLimit(TimeLimitMinutes));

        var variation = sequence % (TimeLimitMinutes.HasValue ? 8 : 6);
        var codes = Controls.ToList();
        if (variation == 1 && codes.Count > 0)
            codes.RemoveAt(codes.Count / 2);
        else if (variation == 2)
        {
            var extra = Enumerable.Range(31, codes.Count + 1).First(code => !codes.Contains(code));
            codes.Insert(codes.Count / 2, extra);
        }
        else if (variation == 3 && codes.Count > 1)
        {
            var different = codes.FindIndex(code => code != codes[0]);
            if (different > 0)
                (codes[0], codes[different]) = (codes[different], codes[0]);
        }

        var finish = receivedAt.AddSeconds(-20);
        var duration = TimeLimitMinutes is int limit && variation is 6 or 7
            ? TimeSpan.FromSeconds(limit * 60L + variation - 6)
            : TimeSpan.FromMinutes((codes.Count + 1) * 3);
        var start = finish - duration;
        var punches = codes.Select((code, index) => new CardPunch(code,
            start.AddTicks(duration.Ticks / (codes.Count + 1) * (index + 1)))).ToArray();
        return new CardReadoutInput(Chip, receivedAt, variation == 4 ? null : start, variation == 5 ? null : finish, punches);
    }

    private CardReadoutInput CreateRogaineReadout(DateTimeOffset receivedAt, int sequence, RogaineRules rules)
    {
        var variation = TeamVariation ?? sequence % 8;
        var codes = Controls.Reverse().Distinct().ToList();
        if (variation == 1 && codes.Count > 1)
            codes.RemoveAt(codes.Count - 1);
        if (variation == 2 && codes.Count > 0)
            codes.Add(codes[0]);
        if (variation == 3)
            codes.Add(Enumerable.Range(31, Controls.Length + 1).First(code => !Controls.Contains(code)));

        var maxOvertimeSeconds = (rules.MaxOvertimeMinutes ?? 1) * 60L;
        var offsetSeconds = variation switch
        {
            1 when SharedStart.HasValue => -40,
            2 => 1, 3 => 61, 6 => maxOvertimeSeconds, 7 => maxOvertimeSeconds + 1, _ => -30
        };
        var duration = TimeSpan.FromSeconds(rules.LimitMinutes * 60L + offsetSeconds);
        var finish = SharedStart?.Add(duration) ?? receivedAt.AddSeconds(-20);
        var start = SharedStart ?? finish - duration;
        var punches = codes.Select((code, index) => new CardPunch(code,
            start.AddTicks(duration.Ticks / (codes.Count + 1) * (index + 1)))).ToArray();
        return new CardReadoutInput(Chip, receivedAt, variation == 4 ? null : start, variation == 5 ? null : finish, punches);
    }
}

internal static class ReadoutSimulation
{
    private const int FirstUnregisteredChip = 8_900_001;
    private const int UnregisteredChipOdds = 40;

    internal static Queue<SimulationSample> CreateRelaySamples(RelaySnapshot snapshot, IReadOnlyList<ParticipantRow> participants)
    {
        var chips = participants.ToDictionary(row => row.Id, row => EventStore.ParseChip(row.Chip));
        var samples = new List<SimulationSample>();
        for (var teamIndex = 0; teamIndex < snapshot.Teams.Count; teamIndex++)
        {
            var result = snapshot.Teams[teamIndex];
            var start = result.Legs.FirstOrDefault()?.Start;
            foreach (var leg in result.Legs)
            {
                if (start is not { } from || leg.Course is not { } course)
                    break;
                var duration = TimeSpan.FromSeconds(260 + 37 * course.GetControlCodes().Length + 13 * (teamIndex % 7));
                if (course.TimeLimitMinutes is int limit && duration > TimeSpan.FromMinutes(limit))
                    duration = TimeSpan.FromMinutes(limit);
                var finish = from + duration;
                if (leg.Member is { } member && chips.GetValueOrDefault(member.ParticipantId) is int chip)
                {
                    var controls = course.GetControlCodes();
                    if (teamIndex % 4 == 2 && leg.Number == 2)
                        controls = controls.Skip(1).ToArray();
                    samples.Add(new SimulationSample(chip, controls, RelayWindow: (from, finish)));
                }
                start = finish;
            }
        }
        if (samples.Count == 0)
            throw new RegistrationException("Для симуляції задайте старт групи й прив’яжіть чип учаснику естафети.");
        samples.Reverse();
        return new Queue<SimulationSample>(samples);
    }

    internal static Queue<SimulationSample> CreateTeamSamples(IReadOnlyList<RogaineTeam> teams, IReadOnlyList<RaceClass> groups,
        IReadOnlyList<Course> courses, IReadOnlyList<ParticipantRow> participants, DateTimeOffset sharedStart)
    {
        var groupCourses = groups.ToDictionary(group => group.Id, group => group.CourseId);
        var courseById = courses.ToDictionary(course => course.Id);
        var chips = participants.ToDictionary(row => row.Id, row => EventStore.ParseChip(row.Chip));
        var samples = new Queue<SimulationSample>();
        for (var index = 0; index < teams.Count; index++)
        {
            var team = teams[index];
            if (!courseById.TryGetValue(groupCourses.GetValueOrDefault(team.ClassId), out var course))
                continue;

            var codes = course.GetControlCodes();
            var firstVariation = (index % 4) switch { 0 => 1, 1 => 6, 2 => 7, _ => 5 };
            var variation = firstVariation;
            foreach (var member in team.Members)
            {
                if (chips.GetValueOrDefault(member.ParticipantId) is not int chip)
                    continue;
                samples.Enqueue(new SimulationSample(chip, codes, TimeLimitMinutes: course.TimeLimitMinutes,
                    SharedStart: sharedStart, TeamVariation: variation));
                variation = 0;
            }
        }

        if (samples.Count == 0)
            throw new RegistrationException("Додайте команду з дистанцією та прив’яжіть чип хоча б одному учаснику.");
        return samples;
    }

    public static Queue<SimulationSample> CreateSamples(IReadOnlyList<Course> courses, IReadOnlyList<RaceClass> groups,
        IReadOnlyList<ParticipantRow> participants, Random random)
    {
        var controlsByCourse = courses.ToDictionary(course => course.Id, course => (Codes: course.GetControlCodes(), Limit: course.TimeLimitMinutes));
        var groupCourses = groups.ToDictionary(group => group.Name, group => group.CourseId, StringComparer.OrdinalIgnoreCase);
        var fallback = courses.Count == 0 ? (Codes: new[] { 31, 42, 56 }, Limit: (int?)null) : controlsByCourse[courses[0].Id];
        var samples = new Queue<SimulationSample>();
        foreach (var participant in participants)
        {
            if (!int.TryParse(participant.Chip, NumberStyles.None, CultureInfo.InvariantCulture, out var chip) || chip <= 0)
                continue;

            var (codes, limit) = groupCourses.TryGetValue(participant.ClassName ?? "", out var courseId)
                && controlsByCourse.TryGetValue(courseId, out var participantControls) ? participantControls : fallback;
            samples.Enqueue(new SimulationSample(chip, codes, TimeLimitMinutes: limit));
            if (random.Next(UnregisteredChipOdds) == 0)
                samples.Enqueue(new SimulationSample(FirstUnregisteredChip, codes, UseUnregisteredChip: true, TimeLimitMinutes: limit));
        }

        if (samples.Count == 0)
        {
            foreach (var chip in Enumerable.Range(FirstUnregisteredChip, 5))
                samples.Enqueue(new SimulationSample(chip, fallback.Codes, UseUnregisteredChip: true, TimeLimitMinutes: fallback.Limit));
        }

        return samples;
    }
}
