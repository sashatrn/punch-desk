namespace PunchDesk.Views;

internal static class SetupCopyName
{
    internal static string Suggest(string name, IEnumerable<string> existingNames)
    {
        var taken = existingNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidate = $"{name} (копія)";
        for (var number = 2; taken.Contains(candidate); number++)
            candidate = $"{name} (копія {number})";

        return candidate;
    }
}
