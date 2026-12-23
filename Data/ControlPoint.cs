using System.Globalization;

namespace PunchDesk.Data;

internal sealed record GeoPosition(double Latitude, double Longitude);

internal sealed record MapPosition(double X, double Y, string Unit = "mm");

internal sealed record ControlPoint(string Name, int? Code, string Kind = "Control", GeoPosition? Position = null,
    MapPosition? MapPosition = null, long Id = 0)
{
    internal int? AssignedPoints { get; init; }
    internal bool IsRogaineControl { get; init; }
    public int? Points => IsRogaineControl ? AssignedPoints ?? RogaineRules.DefaultControlPoints : null;
    public string CodeText => Code?.ToString(CultureInfo.InvariantCulture) ?? "—";
    public string PositionText => Position is { } geo
        ? FormattableString.Invariant($"{geo.Latitude:G10}, {geo.Longitude:G10}") : "—";
    public string MapPositionText => MapPosition is { } map
        ? FormattableString.Invariant($"{map.X:G10}, {map.Y:G10} {(map.Unit == "mm" ? "мм" : "пкс")}") : "—";

    internal bool CanMerge(ControlPoint other) => Name == other.Name && Kind == other.Kind && Code == other.Code
        && (Position is null || other.Position is null || Position == other.Position)
        && (MapPosition is null || other.MapPosition is null || MapPosition == other.MapPosition);
}
