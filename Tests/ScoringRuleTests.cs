using PunchDesk.Data;
using Xunit;

namespace PunchDesk.Tests;

public sealed class ScoringRuleTests
{
    [Fact]
    public void BuiltInFormulasMatchThePreviousImplementations()
    {
        var thousand = BuiltInScoringRules.Individual(ResultScoring.ThousandPoints)!.Individual!;
        Assert.Null(thousand.Unplaced);
        var leader = TimeSpan.FromTicks(119_457_053);
        foreach (var elapsed in new[] { leader, leader + TimeSpan.FromTicks(1), leader + TimeSpan.FromSeconds(3.308),
                     leader + TimeSpan.FromHours(1), TimeSpan.FromHours(23) })
            Assert.Equal((int)Math.Round(1000m * leader.Ticks / elapsed.Ticks, MidpointRounding.AwayFromZero),
                thousand.Score(1, leader, elapsed));
        Assert.Equal(2, thousand.Score(1, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(2000)));

        var school = BuiltInScoringRules.Individual(ResultScoring.SideBySide)!.Individual!;
        var military = BuiltInScoringRules.Individual(ResultScoring.Military)!.Individual!;
        Assert.Equal(0, school.Unplaced);
        Assert.Equal(0, military.Unplaced);
        for (var place = 1; place <= 110; place++)
        {
            Assert.Equal(place <= 4 ? new[] { 100, 95, 90, 85 }[place - 1] : Math.Max(1, 89 - place),
                school.Score(place, default, default));
            Assert.Equal(place <= 4 ? new[] { 45, 42, 40, 38 }[place - 1] : Math.Max(1, 41 - place),
                military.Score(place, default, default));
        }
    }

    [Fact]
    public void TeamPresetsResolveTheExistingCategoriesAndQuotas()
    {
        var schools = BuiltInScoringRules.Team(TeamScoring.SideBySide)!.Team!;
        Assert.Equal(6, schools.Resolve("Мікси 5-6 класи", null)!.Take);
        Assert.Equal(4, schools.Resolve("Ж11–12", null)!.Take);
        Assert.Equal("5–9 класи", schools.Resolve("Відкрита", "junior")!.Name);
        Assert.Null(schools.Resolve("Відкрита", null));
        Assert.Null(schools.Resolve("Ж11–12", ScoringCategory.Excluded));
        var military = BuiltInScoringRules.Team(TeamScoring.Military)!.Team!;
        Assert.Equal("ВВНЗ", military.Resolve("Ч ввнз", null)!.Name);
        Assert.Equal("ЗСУ", military.Resolve("Ж зсу", null)!.Name);
        Assert.Equal("Загальний залік", military.Resolve("Відкрита", null)!.Name);
        Assert.Null(military.Resolve("Ж зсу", null)!.Take);
    }

    [Fact]
    public void CategoryQuotaCanBeEditedWithoutChangingTheMatchingRule()
    {
        var original = BuiltInScoringRules.Team(TeamScoring.SideBySide)!;
        var updated = ScoringToml.Parse(ScoringToml.EditForm(original.Source, original.Name, null, null, null, null,
            new Dictionary<string, string?> { ["junior"] = "5" }));
        Assert.Equal(5, updated.Team!.Resolve("Д 5–6", null)!.Take);
        Assert.Equal(4, updated.Team.Resolve("Ж11-12", null)!.Take);
    }

    [Theory]
    [InlineData("System(1)")]
    [InlineData("[filename]")]
    [InlineData("2 ** 99")]
    [InlineData("'текст'")]
    [InlineData("1; 2")]
    public void FormulaRejectsUnknownFunctionsAndUnsupportedExpressions(string formula) =>
        Assert.Throws<RegistrationException>(() => ScoringFormula.Parse(formula));

    [Fact]
    public void ValidatesSchemaAndKeepsCopiesIndependent()
    {
        var original = BuiltInScoringRules.Team(TeamScoring.SideBySide)!;
        var copy = ScoringToml.Parse(ScoringToml.Copy(original, "Шкільна ліга"));
        Assert.NotEqual(original.Id, copy.Id);
        Assert.Equal("Шкільна ліга", copy.Name);
        Assert.Equal(ScoringRuleType.Team, copy.Type);
        Assert.Equal(6, copy.Team!.Resolve("Ч 5–6", null)!.Take);
        Assert.Throws<RegistrationException>(() => ScoringToml.Parse(original.Source.Replace("schema_version = 1", "schema_version = 2")));
        Assert.Throws<RegistrationException>(() => ScoringToml.Parse(original.Source.Replace("include_zero_points", "include_zreo_points")));
        Assert.Throws<RegistrationException>(() => ScoringToml.Parse(original.Source.Replace("take = 6", "take = 0")));
        var custom = ScoringFormula.Parse("If([place] <= 2, Round(10 / [place]), 0)")!;
        Assert.Equal(5, custom.Evaluate(2, default, default));
        Assert.Throws<RegistrationException>(() => ScoringFormula.Parse("1 / ([place] - 1)")!.Evaluate(1, default, default));
    }
}
