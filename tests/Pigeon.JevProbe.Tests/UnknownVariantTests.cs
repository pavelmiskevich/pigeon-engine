using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pigeon.JevProbe.Tests;

/// <summary>
/// Неизвестный вариант в распределении вероятностей (#99): разбор ответа отвечает ошибкой схемы,
/// а сводка по уже записанному результату считает такую запись ошибкой и не роняет весь отчёт.
/// </summary>
public sealed class UnknownVariantTests
{
    /// <summary>Вариант ситуации <c>late_night_toilet</c> — во взятых ситуациях его нет.</summary>
    private const string Foreign = "poop_taskbar_corner";

    private static readonly Scenario QuietMorning = ScenarioFor("quiet_morning");
    private static readonly Scenario TiredEvening = ScenarioFor("tired_evening");

    public static TheoryData<string, string> FixtureResponses()
    {
        var data = new TheoryData<string, string>();
        foreach (var (model, situation, _) in JevFixtures.SuccessfulResponses())
        {
            data.Add(model, situation);
        }

        return data;
    }

    /// <summary>Настоящие ответы S0.10 разбираются: ни один настоящий ключ не считается посторонним.</summary>
    [Theory]
    [MemberData(nameof(FixtureResponses))]
    public void Parse_RealResponse_MatchesItsSituation(string model, string situation)
    {
        var scenario = ScenarioFor(situation);

        var parsed = ResponseParser.Parse(JevFixtures.Response(model, situation), scenario);

        Assert.Contains(parsed.Choice, scenario.Situation.Options.Select(o => o.Key).ToList());
    }

    /// <summary>
    /// Ключ распределения вне списка вариантов ситуации — ошибка схемы. Молча принявший его ответ
    /// потом валил всю сводку (#99).
    /// </summary>
    [Fact]
    public void Parse_ProbabilityKeyOutsideTheSituation_IsASchemaError()
    {
        var body = JevFixtures.WithProbabilities(
            JevFixtures.Response(JevFixtures.Model, "quiet_morning"),
            new Dictionary<string, double> { ["observe_cursor"] = 0.1, [Foreign] = 0.9 });

        var error = Assert.Throws<FormatException>(() => ResponseParser.Parse(body, QuietMorning));

        Assert.Contains(Foreign, error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Выбор вне списка отсекается — как и раньше, но распределение разбирается до проверки выбора:
    /// комментарий про прежнее место стоит держать точным (#99).
    /// </summary>
    [Fact]
    public void Parse_ChoiceOutsideTheSituation_IsASchemaError()
    {
        var body = JevFixtures.WithChoice(JevFixtures.Response(JevFixtures.Model, "quiet_morning"), Foreign);

        var error = Assert.Throws<FormatException>(() => ResponseParser.Parse(body, QuietMorning));

        Assert.Contains(Foreign, error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Чужой choice и сломанное распределение одновременно: распределение разбирается первым, поэтому
    /// ошибка приходит из него, а не из выбора. Классификация та же — обе ошибки схема, тест фиксирует
    /// порядок проверок (#99).
    /// </summary>
    [Fact]
    public void Parse_ForeignChoiceWithBrokenProbabilities_FailsOnTheDistributionFirst()
    {
        var root = JsonNode.Parse(JevFixtures.WithChoice(JevFixtures.Response(JevFixtures.Model, "quiet_morning"), Foreign))!.AsObject();
        root["answers"]!["intent"]!["probabilities"]!["observe_cursor"] = "не число";

        var error = Assert.Throws<InvalidOperationException>(() => ResponseParser.Parse(root.ToJsonString(), QuietMorning));

        Assert.DoesNotContain(Foreign, error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Пустой choice проходил разбор, а в сводке становился лидером с пустым именем и валил отчёт
    /// на чужом ключе распределения (#99).
    /// </summary>
    [Fact]
    public void Parse_EmptyChoice_IsASchemaError()
    {
        var body = JevFixtures.WithChoice(JevFixtures.Response(JevFixtures.Model, "quiet_morning"), string.Empty);

        var error = Assert.Throws<FormatException>(() => ResponseParser.Parse(body, QuietMorning));

        Assert.Contains("пустой", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// results.jsonl, записанный версией до проверки ключей: в распределении лидирует посторонний
    /// вариант. Такая запись — ошибка схемы, а сценарий без неё всё равно попадает в отчёт (#99).
    /// </summary>
    [Fact]
    public void Report_AStoredRecordWithAForeignProbability_IsAnErrorAndTheRestIsReported()
    {
        var broken = RoundTrip(StoredRecord(QuietMorning, QuietMorning.Situation.Options[0].Key, ForeignLeader(QuietMorning)));
        var healthy = RoundTrip(StoredRecord(TiredEvening, TiredEvening.Situation.Options[0].Key, null));

        var summary = Report.Build([broken, healthy]);

        Assert.Contains("## Ошибки", summary, StringComparison.Ordinal);
        Assert.Contains(Foreign, summary, StringComparison.Ordinal);
        Assert.Contains("schema: 1", summary, StringComparison.Ordinal);
        Assert.Contains($"| `{JevFixtures.Model}` | plain |", summary, StringComparison.Ordinal);
    }

    /// <summary>Так же ведёт себя запись с посторонним вариантом в <c>choice</c> без распределения.</summary>
    [Fact]
    public void Report_AStoredRecordWithAForeignChoice_IsAnErrorToo()
    {
        var broken = RoundTrip(StoredRecord(QuietMorning, Foreign, null));
        var healthy = RoundTrip(StoredRecord(TiredEvening, TiredEvening.Situation.Options[0].Key, null));

        var summary = Report.Build([broken, healthy]);

        Assert.Contains("## Ошибки", summary, StringComparison.Ordinal);
        Assert.Contains(Foreign, summary, StringComparison.Ordinal);
        Assert.Contains("schema: 1", summary, StringComparison.Ordinal);
        Assert.Contains($"| `{JevFixtures.Model}` | plain |", summary, StringComparison.Ordinal);
    }

    /// <summary>
    /// Запись ok с пустым choice: до фикса она проходила пометку и валила сводку чужим ключом;
    /// теперь — ошибка схемы, остальное в отчёте как обычно (#99).
    /// </summary>
    [Fact]
    public void Report_AStoredRecordWithAnEmptyChoice_IsAnErrorToo()
    {
        var broken = RoundTrip(StoredRecord(QuietMorning, string.Empty, null));
        var healthy = RoundTrip(StoredRecord(TiredEvening, TiredEvening.Situation.Options[0].Key, null));

        var summary = Report.Build([broken, healthy]);

        Assert.Contains("## Ошибки", summary, StringComparison.Ordinal);
        Assert.Contains("Jev вернул пустой choice", summary, StringComparison.Ordinal);
        Assert.Contains("schema: 1", summary, StringComparison.Ordinal);
        Assert.Contains($"| `{JevFixtures.Model}` | plain |", summary, StringComparison.Ordinal);
    }

    /// <summary>Так же ведёт себя запись ok без choice вовсе — строка results.jsonl это поле не сохранила.</summary>
    [Fact]
    public void Report_AStoredRecordWithoutAChoice_IsAnErrorToo()
    {
        var broken = RoundTrip(StoredRecord(QuietMorning, null!, null));
        var healthy = RoundTrip(StoredRecord(TiredEvening, TiredEvening.Situation.Options[0].Key, null));

        var summary = Report.Build([broken, healthy]);

        Assert.Contains("## Ошибки", summary, StringComparison.Ordinal);
        Assert.Contains("Jev вернул пустой choice", summary, StringComparison.Ordinal);
        Assert.Contains("schema: 1", summary, StringComparison.Ordinal);
    }

    /// <summary>У строки с ошибкой транспорта варианта нет: сверять не с чем, отметки она не получает.</summary>
    [Fact]
    public void ProbeRecord_AnErrorResponse_HasNoVariantToMark()
    {
        var scenarios = ScenarioCatalog.All.ToDictionary(s => s.Key, StringComparer.Ordinal);
        var failed = StoredRecord(QuietMorning, null!, null) with { Outcome = Outcomes.Timeout };

        Assert.Null(failed.UnknownVariant(scenarios));
    }

    /// <summary>
    /// Запись со сценарием, которого в каталоге уже нет (строка старше каталога): сверять не с чем,
    /// ошибки нет — поведение сознательное, тест его фиксирует (#99).
    /// </summary>
    [Fact]
    public void ProbeRecord_AScenarioThatIsNotInTheCatalog_IsNotChecked()
    {
        var scenarios = ScenarioCatalog.All.ToDictionary(s => s.Key, StringComparer.Ordinal);
        var stale = StoredRecord(QuietMorning, Foreign, null) with { Situation = "no_such_situation" };

        Assert.Null(stale.UnknownVariant(scenarios));
    }

    /// <summary>
    /// Строка ok с уже проставленной ошибкой проверяется на чужие варианты наравне с остальными:
    /// лишний фильтр по <c>Error</c> пропускал её к сводке и ронял её (#99).
    /// </summary>
    [Fact]
    public void Report_AStoredOkRecordWithErrorAndAForeignChoice_IsAnErrorToo()
    {
        var broken = RoundTrip(StoredRecord(QuietMorning, Foreign, null) with { Error = "сбой записи" });
        var healthy = RoundTrip(StoredRecord(TiredEvening, TiredEvening.Situation.Options[0].Key, null));

        var summary = Report.Build([broken, healthy]);

        Assert.Contains("## Ошибки", summary, StringComparison.Ordinal);
        Assert.Contains(Foreign, summary, StringComparison.Ordinal);
        Assert.Contains("schema: 1", summary, StringComparison.Ordinal);
        Assert.Contains($"| `{JevFixtures.Model}` | plain |", summary, StringComparison.Ordinal);
    }

    /// <summary>Сводка по записанным ответам собирается целиком и без ошибок.</summary>
    [Fact]
    public void Report_StoredFixtureRecords_AreReportedWithoutErrors()
    {
        var records = JevFixtures.SuccessfulResponses()
            .Select(f => ParsedRecord(ScenarioFor(f.Situation), f.Model, f.Body))
            .ToList();

        var summary = Report.Build(records);

        Assert.Contains("# Замер Jev — сводка", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("## Ошибки", summary, StringComparison.Ordinal);
    }

    private static Scenario ScenarioFor(string situation) =>
        ScenarioCatalog.All.Single(s => s.Archetype.Key == "balanced" && s.Situation.Key == situation);

    /// <summary>Вариант вне списка ситуации с наибольшей вероятностью — он и становился лидером.</summary>
    private static Dictionary<string, double> ForeignLeader(Scenario scenario) =>
        new(StringComparer.Ordinal) { [scenario.Situation.Options[0].Key] = 0.1, [Foreign] = 0.9 };

    private static ProbeRecord StoredRecord(Scenario scenario, string choice, Dictionary<string, double>? probabilities) => new()
    {
        Index = 0,
        Model = JevFixtures.Model,
        Variant = "plain",
        Archetype = scenario.Archetype.Key,
        Situation = scenario.Situation.Key,
        Repetition = 0,
        Outcome = Outcomes.Ok,
        HttpStatus = 200,
        LatencyMs = 900,
        Choice = choice,
        Probabilities = probabilities,
        Confidence = 0.5,
    };

    /// <summary>Запись как после разбора ответа фикстуры — то, что попало бы в results.jsonl.</summary>
    private static ProbeRecord ParsedRecord(Scenario scenario, string model, string body)
    {
        var parsed = ResponseParser.Parse(body, scenario);
        return RoundTrip(new ProbeRecord
        {
            Index = 0,
            Model = model,
            Variant = "plain",
            Archetype = scenario.Archetype.Key,
            Situation = scenario.Situation.Key,
            Repetition = 0,
            Outcome = Outcomes.Ok,
            HttpStatus = 200,
            LatencyMs = 900,
            ModelSnapshot = parsed.ModelSnapshot,
            Provider = parsed.Provider,
            InputTokens = parsed.InputTokens,
            Cost = parsed.Cost,
            Choice = parsed.Choice,
            Probabilities = parsed.Probabilities,
            Confidence = parsed.Confidence,
            React = parsed.React,
            Remember = parsed.Remember,
        });
    }

    /// <summary>Путь <c>--report-only</c>: запись проходит через строку results.jsonl.</summary>
    private static ProbeRecord RoundTrip(ProbeRecord record) =>
        JsonSerializer.Deserialize<ProbeRecord>(JsonSerializer.Serialize(record, ProbeJson.Lines), ProbeJson.Lines)!;
}
