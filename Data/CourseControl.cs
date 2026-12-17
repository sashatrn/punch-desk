using System.Globalization;

namespace PunchDesk.Data;

internal sealed record CourseControl(string Name, int Code)
{
    internal static int? ParseCode(string? text) =>
        int.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var code) && code > 0 ? code : null;

    internal static string FormatCode(int code) => code.ToString(CultureInfo.InvariantCulture);
}
