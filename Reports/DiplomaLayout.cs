using System.Text.Json;
using System.Text.RegularExpressions;

namespace PunchDesk.Reports;

internal sealed record DiplomaField(double X, double Y, double Width, double FontSize, double FontWeight = 600,
    string Align = "center", bool Enabled = true);

internal sealed record DiplomaLayout(double Width, double Height, string FontFamily, string Color, bool OnePerTeam,
    DiplomaField ParticipantName, DiplomaField TeamName, DiplomaField ClassName, DiplomaField Place)
{
    internal const string ShantellSans = "Shantell Sans";
    internal const string ShantellSemibold = "Shantell Sans SemiBold";

    public bool ShowTeamNameWithoutParticipant { get; init; } = true;

    internal static DiplomaLayout Default { get; } = new(210, 297, ShantellSans, "#1f2c27", false,
        new(16, 84, 178, 20), new(53, 98, 144, 18, Enabled: false),
        new(132, 113, 48, 16), new(29, 113, 25, 20, FontWeight: 700));

    internal static async Task<DiplomaLayout> ReadAsync(Stream stream)
    {
        // A layout is a small JSON document. Bound the read for non-seekable picker streams too.
        var buffer = new byte[1024 * 1024 + 1];
        var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, false);
        if (length == buffer.Length)
            throw new InvalidDataException("Файл налаштувань дипломів має бути меншим за 1 МБ.");

        using var json = JsonDocument.Parse(buffer.AsMemory(0, length), new JsonDocumentOptions { AllowTrailingCommas = true });
        var input = Object(json.RootElement, "diplomas");
        if (input.ValueKind == JsonValueKind.Undefined)
            throw new InvalidDataException("У файлі JSON немає секції diplomas.");

        var page = Object(input, "page");
        var width = Number(page, "width", Default.Width, 1, 5080);
        var height = Number(page, "height", Default.Height, 1, 5080);
        var fields = Object(input, "fields");
        if (fields.ValueKind != JsonValueKind.Undefined)
            foreach (var field in fields.EnumerateObject())
                if (field.Name is not ("participantName" or "teamName" or "className" or "place"))
                    throw new InvalidDataException($"Невідоме поле диплома «{field.Name}».");

        var teamMode = String(input, "teamMode", "members");
        if (teamMode is not ("members" or "team"))
            throw new InvalidDataException("Для teamMode виберіть members або team.");

        var color = String(input, "color", Default.Color);
        if (!Regex.IsMatch(color, @"\A#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{6})\z"))
            throw new InvalidDataException("Колір диплома має бути у форматі #RGB або #RRGGBB.");

        var fonts = String(input, "fontFamily", Default.FontFamily)
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var family = fonts.Select(SupportedFont).FirstOrDefault(font => font is not null)
            ?? throw new InvalidDataException("Виберіть шрифт Shantell Sans або Liberation Sans.");
        return new DiplomaLayout(width, height, family, color, teamMode == "team",
            ReadField("participantName", Default.ParticipantName), ReadField("teamName", Default.TeamName),
            ReadField("className", Default.ClassName), ReadField("place", Default.Place));

        DiplomaField ReadField(string name, DiplomaField fallback)
        {
            var field = Object(fields, name);
            var result = new DiplomaField(Number(field, "x", fallback.X, 0), Number(field, "y", fallback.Y, 0),
                Number(field, "width", fallback.Width, 0.1), Number(field, "fontSize", fallback.FontSize, 0.1, 1000),
                Number(field, "fontWeight", fallback.FontWeight, 1, 1000), String(field, "align", fallback.Align),
                Boolean(field, "enabled", fallback.Enabled));

            if (result.Align is not ("left" or "right" or "center"))
                throw new InvalidDataException($"Невідоме вирівнювання поля «{name}».");
            if (result.Enabled && (result.X + result.Width > width || result.Y > height))
                throw new InvalidDataException($"Поле «{name}» виходить за межі аркуша.");
            return result;
        }
    }

    private static string? SupportedFont(string name) => name.ToLowerInvariant() switch
    {
        "shantell sans" => ShantellSans,
        "liberation sans" or "arial" or "sans-serif" => ReportPdf.FontFamily,
        _ => null
    };

    private static JsonElement Object(JsonElement parent, string name)
    {
        if (parent.ValueKind == JsonValueKind.Undefined)
            return default;
        if (parent.ValueKind == JsonValueKind.Object)
        {
            if (!parent.TryGetProperty(name, out var value))
                return default;
            if (value.ValueKind == JsonValueKind.Object)
                return value;
        }
        throw new InvalidDataException($"«{name}» має бути об’єктом JSON.");
    }

    private static double Number(JsonElement parent, string name, double fallback, double min, double max = double.MaxValue)
    {
        if (parent.ValueKind == JsonValueKind.Undefined || !parent.TryGetProperty(name, out var value))
            return fallback;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && number >= min && number <= max)
            return number;
        throw new InvalidDataException($"«{name}» має містити число в допустимих межах.");
    }

    private static string String(JsonElement parent, string name, string fallback)
    {
        if (parent.ValueKind == JsonValueKind.Undefined || !parent.TryGetProperty(name, out var value))
            return fallback;
        return value.ValueKind == JsonValueKind.String ? value.GetString()!
            : throw new InvalidDataException($"«{name}» має містити текст.");
    }

    private static bool Boolean(JsonElement parent, string name, bool fallback)
    {
        if (parent.ValueKind == JsonValueKind.Undefined || !parent.TryGetProperty(name, out var value))
            return fallback;
        return value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean()
            : throw new InvalidDataException($"«{name}» має бути true або false.");
    }
}
