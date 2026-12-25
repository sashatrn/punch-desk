using Microsoft.VisualBasic.FileIO;

namespace PunchDesk.Data;

internal sealed class ClipboardTable(IReadOnlyList<string[]> rows)
{
    internal const int RentalField = 5;
    internal const int TeamField = 6;
    internal const int TeamNumberField = 7;
    internal const int StartNumberField = 8;
    internal const int RelayLegField = StartNumberField + 1;
    internal const int FieldCount = RelayLegField + 1;
    internal const string TeamNumberHeader = "№ команди";
    private static readonly string[] TeamHeaders = ["команда", "назва команди", "team", "team name"];
    private static readonly string[][] HeaderNames =
    [
        ["прізвище", "surname", "last name", "family name"],
        ["ім'я", "ім’я", "імʼя", "імя", "name", "first name", "given name"],
        ["група", "клас", "категорія", "class", "category", "group"],
        ["клуб", "команда", "клуб / команда", "організація", "club", "team", "organisation", "organization"],
        ["чип", "чіп", "№ чипа", "номер чипа", "номер чіпа", "si", "si-card", "si card", "chip", "card", "card number"],
        ["оренда", "орендований чип", "орендований чіп", "rental", "rented", "rented chip"],
        TeamHeaders,
        [TeamNumberHeader, "номер команди", "team number", "team no", "team no."],
        ["№", "стартовий номер", "№ учасника", "номер учасника", "bib", "bib number", "start number"],
        ["етап", "№ етапу", "leg", "leg number"]
    ];

    public int Width => rows.Max(row => row.Length);
    public bool HasHeader => HasHeaders(includeTeam: false);

    internal bool HasHeaders(bool includeTeam, bool includeRelay = false) => Enumerable.Range(0, FieldCount)
        .Count(field => DefaultColumn(field, hasHeader: true, includeTeam, includeRelay) >= 0) >= 2;

    public static ClipboardTable Parse(string text)
    {
        using var parser = new TextFieldParser(new StringReader(text))
        {
            Delimiters = ["\t"],
            HasFieldsEnclosedInQuotes = true,
            TrimWhiteSpace = false,
        };
        var data = new List<string[]>();
        try
        {
            while (!parser.EndOfData)
            {
                if (parser.ReadFields() is { } row && row.Any(cell => !string.IsNullOrWhiteSpace(cell)))
                    data.Add(row);
            }
        }
        catch (MalformedLineException error)
        {
            throw new RegistrationException($"Рядок {error.LineNumber} не вдалося прочитати. Скопіюйте клітинки з Excel ще раз.");
        }

        if (data.Count == 0 || data.All(row => row.Length < 2))
            throw new RegistrationException("Скопіюйте з Excel або Google Sheets діапазон із кількох стовпців.");

        return new ClipboardTable(data);
    }

    public string ColumnLabel(int index, bool hasHeader)
    {
        var example = hasHeader ? rows[0].ElementAtOrDefault(index)?.Trim() : null;
        return string.IsNullOrEmpty(example) ? $"Стовпець {index + 1}" : $"{index + 1} · {example}";
    }

    public int DefaultColumn(int field, bool hasHeader, bool includeTeam = false, bool includeRelay = false)
    {
        if ((includeTeam && field == StartNumberField) || (!includeTeam && field is TeamField or TeamNumberField) ||
            (field == RelayLegField && !includeRelay))
            return -1;
        if (!hasHeader)
            return field < RentalField && field < Width ? field : -1;
        return Array.FindIndex(rows[0], text => Matches(HeaderNames[field], text) &&
            !(includeTeam && field == 3 && Matches(TeamHeaders, text)));
    }

    public List<ParticipantRow> CreateRows(IReadOnlyList<int> mapping, bool hasHeader) =>
        rows.Skip(hasHeader ? 1 : 0).Select(row =>
        {
            var rental = mapping.Count > RentalField ? Cell(row, mapping[RentalField]) : "";
            return new ParticipantRow
            {
                FamilyName = Cell(row, mapping[0]), GivenName = Cell(row, mapping[1]),
                ClassName = Cell(row, mapping[2]), Club = Cell(row, mapping[3]), Chip = Cell(row, mapping[4]),
                IsChipRented = rental != "0",
                InvalidRentalValue = rental is not ("" or "0" or "1"),
                ImportTeamName = mapping.Count > TeamField ? Cell(row, mapping[TeamField]) : null,
                ImportTeamNumber = mapping.Count > TeamNumberField ? Cell(row, mapping[TeamNumberField]) : null,
                StartNumber = mapping.Count > StartNumberField ? Cell(row, mapping[StartNumberField]) : "",
                ImportRelayLeg = mapping.Count > RelayLegField ? Cell(row, mapping[RelayLegField]) : null
            };
        }).ToList();

    private static string Cell(string[] row, int column) =>
        column >= 0 && column < row.Length ? row[column].Trim() : "";

    private static bool Matches(string[] names, string value) =>
        names.Contains(value.Trim().TrimStart('\uFEFF'), StringComparer.OrdinalIgnoreCase);
}
