namespace PunchDesk.Data;

public enum PunchMatch { Recorded, Matched, Missing, Extra, OutOfOrder }

public sealed record PunchComparison(int? ExpectedCode, CardPunch? Punch, PunchMatch Match)
{
    public string? ExpectedName { get; init; }
}

public static class CourseCheck
{
    internal static IReadOnlyList<PunchComparison> CompareUnordered(Course? course, IReadOnlyList<CardPunch> punches)
    {
        if (course is null)
            return Compare(null, punches);

        var remaining = course.GetControlCodes().ToHashSet();
        return punches.Select(punch => remaining.Remove(punch.Code)
            ? new PunchComparison(punch.Code, punch, PunchMatch.Matched)
            : new PunchComparison(null, punch, PunchMatch.Extra)).ToArray();
    }

    public static IReadOnlyList<PunchComparison> Compare(Course? course, IReadOnlyList<CardPunch> punches)
    {
        if (course is null)
            return punches.Select(punch => new PunchComparison(null, punch, PunchMatch.Recorded)).ToArray();

        var expected = course.GetControls();

        // Longest common subsequence matches each occurrence once while preserving both orders.
        var lengths = new int[expected.Length + 1, punches.Count + 1];
        for (var control = expected.Length - 1; control >= 0; control--)
        {
            for (var punch = punches.Count - 1; punch >= 0; punch--)
            {
                lengths[control, punch] = expected[control].Code == punches[punch].Code
                    ? 1 + lengths[control + 1, punch + 1]
                    : Math.Max(lengths[control + 1, punch], lengths[control, punch + 1]);
            }
        }

        var rows = new List<PunchComparison>();
        var missingRows = new Dictionary<int, Queue<int>>();
        var unmatchedPunchRows = new List<int>();
        var expectedIndex = 0;
        var punchIndex = 0;
        while (expectedIndex < expected.Length || punchIndex < punches.Count)
        {
            if (expectedIndex < expected.Length && punchIndex < punches.Count
                && expected[expectedIndex].Code == punches[punchIndex].Code)
            {
                var control = expected[expectedIndex++];
                rows.Add(new PunchComparison(control.Code, punches[punchIndex++], PunchMatch.Matched) { ExpectedName = control.Name });
            }
            else if (expectedIndex < expected.Length && (punchIndex == punches.Count
                || lengths[expectedIndex + 1, punchIndex] >= lengths[expectedIndex, punchIndex + 1]))
            {
                var control = expected[expectedIndex++];
                if (!missingRows.TryGetValue(control.Code, out var positions))
                    missingRows.Add(control.Code, positions = new Queue<int>());
                positions.Enqueue(rows.Count);
                rows.Add(new PunchComparison(control.Code, null, PunchMatch.Missing) { ExpectedName = control.Name });
            }
            else
            {
                unmatchedPunchRows.Add(rows.Count);
                rows.Add(new PunchComparison(null, punches[punchIndex++], PunchMatch.Extra));
            }
        }

        foreach (var index in unmatchedPunchRows)
        {
            if (missingRows.TryGetValue(rows[index].Punch!.Code, out var positions)
                && positions.TryDequeue(out var expectedRow))
            {
                rows[expectedRow] = rows[expectedRow] with { Match = PunchMatch.OutOfOrder };
                rows[index] = rows[index] with { Match = PunchMatch.OutOfOrder };
            }
        }

        return rows;
    }
}
