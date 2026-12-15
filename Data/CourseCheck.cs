using System.Globalization;

namespace PunchDesk.Data;

public enum PunchMatch { Recorded, Matched, Missing, Extra, OutOfOrder }

public sealed record PunchComparison(int? ExpectedCode, CardPunch? Punch, PunchMatch Match);

public static class CourseCheck
{
    public static IReadOnlyList<PunchComparison> Compare(Course? course, IReadOnlyList<CardPunch> punches)
    {
        if (course is null)
            return punches.Select(punch => new PunchComparison(null, punch, PunchMatch.Recorded)).ToArray();

        var expected = course.Controls.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(code => int.Parse(code, CultureInfo.InvariantCulture)).ToArray();

        // Longest common subsequence matches each occurrence once while preserving both orders.
        var lengths = new int[expected.Length + 1, punches.Count + 1];
        for (var control = expected.Length - 1; control >= 0; control--)
        {
            for (var punch = punches.Count - 1; punch >= 0; punch--)
            {
                lengths[control, punch] = expected[control] == punches[punch].Code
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
                && expected[expectedIndex] == punches[punchIndex].Code)
            {
                rows.Add(new PunchComparison(expected[expectedIndex++], punches[punchIndex++], PunchMatch.Matched));
            }
            else if (expectedIndex < expected.Length && (punchIndex == punches.Count
                || lengths[expectedIndex + 1, punchIndex] >= lengths[expectedIndex, punchIndex + 1]))
            {
                var code = expected[expectedIndex++];
                if (!missingRows.TryGetValue(code, out var positions))
                    missingRows.Add(code, positions = new Queue<int>());
                positions.Enqueue(rows.Count);
                rows.Add(new PunchComparison(code, null, PunchMatch.Missing));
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
