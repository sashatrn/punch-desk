using System.Globalization;
using PunchDesk.Data;

namespace PunchDesk.Reports;

internal sealed record SplitReceipt(string Competition, string Participant, string ClassAndCourse, int Chip,
    string Start, string Finish, string? Elapsed, string Status, bool IsTest, IReadOnlyList<SplitReceipt.Row> Rows)
{
    internal sealed record Row(string Control, string? Elapsed, string? Split, string? Issue);

    internal static SplitReceipt From(Competition competition, CardReadout readout, Course? course, IReadOnlyList<CardPunch> punches)
    {
        var assessment = ReadoutAssessment.Evaluate(readout.ParticipantId.HasValue, course, readout.Start, readout.Finish, punches);
        var rows = new List<Row>();
        var previous = readout.Start;
        foreach (var comparison in assessment.Comparison)
        {
            var time = comparison.Punch?.Time;
            var issue = comparison.Match switch
            {
                PunchMatch.Missing => "Пропущено",
                PunchMatch.Extra => "Зайва відмітка",
                PunchMatch.OutOfOrder => "Поза порядком",
                _ => null
            };
            var onCourse = comparison.Match is PunchMatch.Matched or PunchMatch.Recorded;
            rows.Add(new Row((comparison.ExpectedCode ?? comparison.Punch!.Code).ToString(CultureInfo.InvariantCulture),
                Duration(time - readout.Start), onCourse ? Duration(time - previous) : null, issue));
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
            _ => "Помилки на дистанції"
        };
        return new SplitReceipt(competition.DisplayName, readout.ParticipantName ?? $"Чип {readout.Chip}",
            string.Join(" · ", new[] { readout.ClassName, course?.Name }.OfType<string>()), readout.Chip,
            Time(readout.Start), Time(readout.Finish), Duration(assessment.Elapsed), status,
            competition.IsTest || readout.SimulationRunId.HasValue, rows);
    }

    internal static SplitReceipt Sample()
    {
        var start = new DateTimeOffset(2027, 4, 17, 12, 10, 0, TimeSpan.FromHours(3));
        var competition = new Competition(1, "Весняний старт", new DateOnly(2027, 4, 17)) { IsTest = true };
        var course = new Course(1, "Середня дистанція", "33 36 37 57 46 41 35 32 31");
        int[] controls = [33, 36, 37, 57, 47, 41, 35, 32, 31];
        var punches = controls.Select((code, index) => new CardPunch(code, start.AddSeconds(74 + 142 * index))).ToArray();
        var finish = start.AddMinutes(23).AddSeconds(34);
        var readout = new CardReadout(1, 8002886, finish.AddMinutes(1), start, finish, 1,
            "Коваль Тарас", "Юніори", course.Id, punches.Length);
        return From(competition, readout, course, punches);
    }

    private static string Time(DateTimeOffset? value) => value?.ToString("HH:mm:ss", CultureInfo.InvariantCulture) ?? "-";
    private static string? Duration(TimeSpan? value) => value == TimeSpan.Zero ? "00:00" : IndividualResultsReport.FormatDuration(value);
}
