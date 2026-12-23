using System.Globalization;
using PunchDesk.Data;

namespace PunchDesk.Reports;

internal sealed record SplitReceipt(string Competition, string Participant, string ClassAndCourse, int Chip,
    string Start, string Finish, string? Elapsed, string Status, bool IsTest, IReadOnlyList<SplitReceipt.Row> Rows)
{
    private static readonly (PunchMatch Issue, string Mark, string Description)[] Marks =
    [
        (PunchMatch.Missing, "×", "пропущений КП"),
        (PunchMatch.Extra, "+", "зайва відмітка"),
        (PunchMatch.OutOfOrder, "!", "поза порядком")
    ];

    internal sealed record Row(string Control, string? Elapsed, string? Split, PunchMatch? Issue, string? Pace = null)
    {
        internal string ControlLabel => Array.Find(Marks, entry => entry.Issue == Issue).Mark is { } mark
            ? $"{Control}\u00a0{mark}" : Control;
    }

    internal string Legend => string.Join("    ", Marks.Where(mark => Rows.Any(row => row.Issue == mark.Issue))
        .Select(mark => $"{mark.Mark}\u00a0—\u00a0{mark.Description}"));

    internal CurrentStandings? Standings { get; init; }

    internal sealed record Leader(int Place, string Name, string Time);

    internal sealed record CurrentStandings(string Group, string AsOf, int? Place, IReadOnlyList<Leader> Leaders)
    {
        internal static CurrentStandings From(ResultGroup group, long participantId, DateTimeOffset asOf)
        {
            var place = group.Rows.FirstOrDefault(row => row.ParticipantId == participantId)?.Place;
            var leaders = group.Rows.Where(row => row.Place.HasValue).Take(3)
                .Select(row => new Leader(row.Place!.Value, row.Name, Duration(row.Elapsed)!)).ToArray();
            return new CurrentStandings(group.Name, Time(asOf), place, leaders);
        }
    }

    internal static SplitReceipt From(Competition competition, CardReadout readout, Course? course, IReadOnlyList<CardPunch> punches,
        IReadOnlyList<ControlPoint>? controlPoints = null)
    {
        var assessment = ReadoutAssessment.Evaluate(readout.ParticipantId.HasValue, course, readout.Start, readout.Finish, punches,
            competition.Rogaine);
        var positions = (controlPoints ?? []).Where(point => point.Kind == "Control" && point.Code.HasValue)
            .GroupBy(point => point.Code!.Value)
            .ToDictionary(group => group.Key, group =>
            {
                var locations = group.Select(point => point.Position).Distinct().Take(2).ToArray();
                return locations.Length == 1 ? locations[0] : null;
            });
        var rows = new List<Row>();
        var previous = readout.Start;
        CardPunch? previousPunch = null;
        foreach (var comparison in assessment.Comparison)
        {
            var time = comparison.Punch?.Time;
            var onCourse = comparison.Match is PunchMatch.Matched or PunchMatch.Recorded;
            string? pace = null;
            if (comparison.Punch is { } punch)
            {
                if (previousPunch is { } last && positions.GetValueOrDefault(last.Code) is { } from
                    && positions.GetValueOrDefault(punch.Code) is { } to)
                    pace = Pace(time - last.Time, from, to);
                previousPunch = punch;
            }
            rows.Add(new Row(comparison.ExpectedName ?? CourseControl.FormatCode(comparison.Punch!.Code),
                Duration(time - readout.Start), onCourse ? Duration(time - previous) : null,
                onCourse ? null : comparison.Match, pace));
            if (onCourse || comparison.ExpectedCode.HasValue)
                previous = onCourse ? time : null;
        }
        if (readout.Finish.HasValue)
            rows.Add(new Row("Фініш", Duration(assessment.Elapsed), Duration(readout.Finish - previous), null));

        var status = assessment.Status switch
        {
            ReadoutStatus.Ok => "OK",
            ReadoutStatus.Unlinked => "Чип не прив’язано",
            ReadoutStatus.NoCourse => "Дистанцію не призначено",
            ReadoutStatus.Incomplete => "Неповна зчитка",
            ReadoutStatus.InvalidTime => "Некоректний час",
            ReadoutStatus.Disqualified => IndividualResultsReport.StatusLabel(assessment.Status),
            _ => "Помилки на дистанції"
        };
        return new SplitReceipt(competition.DisplayName, readout.ParticipantName ?? $"Чип {readout.Chip}",
            string.Join(" · ", new[] { readout.ClassName, course?.Name }.OfType<string>()), readout.Chip,
            Time(readout.Start), Time(readout.Finish), Duration(assessment.Elapsed), status,
            competition.IsTest || readout.SimulationRunId.HasValue, rows);
    }

    internal static SplitReceipt Sample(bool includeStandings = false)
    {
        var start = new DateTimeOffset(2027, 4, 17, 12, 10, 0, TimeSpan.FromHours(3));
        var competition = new Competition(1, "Весняний старт", new DateOnly(2027, 4, 17)) { IsTest = true };
        var course = new Course(1, "Середня дистанція", "33 36 37 57 46 41 35 32 31");
        int[] controls = [33, 36, 37, 57, 47, 41, 35, 32, 31];
        var punches = controls.Select((code, index) => new CardPunch(code, start.AddSeconds(74 + 142 * index))).ToArray();
        var finish = start.AddMinutes(23).AddSeconds(34);
        var readout = new CardReadout(1, 8002886, finish.AddMinutes(1), start, finish, 1,
            "Коваль Тарас", "Юніори", course.Id, punches.Length);
        var points = controls.Select((code, index) =>
            new ControlPoint(CourseControl.FormatCode(code), code, Position: new GeoPosition(50.23, 28.60 + index * 0.003))).ToArray();
        var receipt = From(competition, readout, course, punches, points);
        return includeStandings ? receipt with
        {
            Standings = new CurrentStandings("Юніори", "12:34:58", null,
                [new(1, "Марчук Олена", "18:14"), new(2, "Бондар Ірина", "19:02"), new(3, "Коваль Софія", "20:17")])
        } : receipt;
    }

    private static string? Pace(TimeSpan? elapsed, GeoPosition from, GeoPosition to)
    {
        if (elapsed is not { Ticks: > 0 } duration)
            return null;

        const double radians = Math.PI / 180;
        const double earthRadiusKm = 6371;
        var latitude = (to.Latitude - from.Latitude) * radians / 2;
        var longitude = (to.Longitude - from.Longitude) * radians / 2;
        var haversine = Math.Pow(Math.Sin(latitude), 2) + Math.Cos(from.Latitude * radians)
            * Math.Cos(to.Latitude * radians) * Math.Pow(Math.Sin(longitude), 2);
        var distance = 2 * earthRadiusKm * Math.Asin(Math.Sqrt(Math.Clamp(haversine, 0, 1)));
        var seconds = Math.Round(duration.TotalSeconds / distance, MidpointRounding.AwayFromZero);
        if (!double.IsFinite(seconds) || seconds >= long.MaxValue)
            return null;

        var total = (long)seconds;
        return FormattableString.Invariant($"{total / 60}:{total % 60:00}");
    }

    private static string Time(DateTimeOffset? value) => value?.ToString("HH:mm:ss", CultureInfo.InvariantCulture) ?? "-";
    private static string? Duration(TimeSpan? value) => value == TimeSpan.Zero ? "00:00" : IndividualResultsReport.FormatDuration(value);
}
