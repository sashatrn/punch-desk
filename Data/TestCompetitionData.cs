using System.Globalization;

namespace PunchDesk.Data;

internal static class TestCompetitionData
{
    private const string ShortCourse = "Коротка";
    private const string MediumCourse = "Середня";
    private const string LongCourse = "Довга";
    private const int ParticipantsPerGroup = 20;
    private const int FirstChip = 8_000_001;

    public static IReadOnlyList<(string Name, string Controls)> Courses { get; } =
    [
        (ShortCourse, "31 32 34 39 45"),
        (MediumCourse, "31 33 36 38 41 43 45"),
        (LongCourse, "31 35 37 42 44 46 41 38 40 45")
    ];

    public static IReadOnlyList<(string Name, string Course)> Groups { get; } =
    [
        ("Початківці", ShortCourse),
        ("Юніори", ShortCourse),
        ("Аматори", MediumCourse),
        ("Ветерани", MediumCourse),
        ("Еліта", LongCourse)
    ];

    private static readonly string[] Clubs = ["Обрій", "Компас", "Меридіан", "Стежка", "Лісова варта"];
    private static readonly string[] FamilyNames =
        ["Бондаренко", "Гнатюк", "Коваль", "Кравченко", "Лисенко", "Мельник", "Поліщук", "Романенко", "Савчук", "Шевченко"];
    private static readonly string[] GivenNames =
        ["Андрій", "Ірина", "Дмитро", "Катерина", "Максим", "Марія", "Олександр", "Олена", "Тарас", "Софія"];

    public static ParticipantRow[] CreateParticipants() =>
        Enumerable.Range(0, Groups.Count * ParticipantsPerGroup)
            .Select(index => new ParticipantRow
            {
                ClassName = Groups[index / ParticipantsPerGroup].Name,
                Club = Clubs[index % Clubs.Length],
                FamilyName = FamilyNames[index / GivenNames.Length],
                GivenName = GivenNames[index % GivenNames.Length],
                Chip = (FirstChip + index).ToString(CultureInfo.InvariantCulture)
            })
            .ToArray();
}
