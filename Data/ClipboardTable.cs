using Microsoft.VisualBasic.FileIO;

namespace PunchDesk.Data;

internal sealed class ClipboardTable(IReadOnlyList<string[]> rows)
{
    private static readonly string[][] HeaderNames =
    [
        ["прізвище", "surname", "last name", "family name"],
        ["ім'я", "ім’я", "імʼя", "імя", "name", "first name", "given name"],
        ["група", "клас", "категорія", "class", "category", "group"],
        ["клуб", "команда", "клуб / команда", "організація", "club", "team", "organisation", "organization"],
        ["чип", "чіп", "№ чипа", "номер чипа", "номер чіпа", "si", "si-card", "si card", "chip", "card", "card number"]
    ];

    public int Width => rows.Max(row => row.Length);
    public bool HasHeader => HeaderNames.Count(names => rows[0].Any(cell => Matches(names, cell))) >= 2;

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

    public int DefaultColumn(int field, bool hasHeader) => hasHeader
        ? Array.FindIndex(rows[0], text => Matches(HeaderNames[field], text))
        : field < Width ? field : -1;

    public List<ParticipantRow> CreateRows(IReadOnlyList<int> mapping, bool hasHeader) =>
        rows.Skip(hasHeader ? 1 : 0).Select(row => new ParticipantRow
        {
            FamilyName = Cell(row, mapping[0]), GivenName = Cell(row, mapping[1]),
            ClassName = Cell(row, mapping[2]), Club = Cell(row, mapping[3]), Chip = Cell(row, mapping[4])
        }).ToList();

    private static string Cell(string[] row, int column) =>
        column >= 0 && column < row.Length ? row[column].Trim() : "";

    private static bool Matches(string[] names, string value) =>
        names.Contains(value.Trim().TrimStart('\uFEFF'), StringComparer.OrdinalIgnoreCase);
}
