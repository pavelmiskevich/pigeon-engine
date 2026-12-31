using System.Text.Json;
using System.Text.Json.Nodes;
using Pigeon.JevProbe;

namespace Pigeon.JevProbe.Tests;

public sealed class ResponseAndReportOnlyTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "pigeon-jevprobe-146-" + Guid.NewGuid().ToString("N"));

    public ResponseAndReportOnlyTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void ResponseParser_NullProbabilityValue_ThrowsFormatException()
    {
        var scenario = ScenarioCatalog.All[0];
        var body = BuildBody(scenario, new JsonObject { [scenario.Situation.Options[0].Key] = null });

        var ex = Assert.Throws<FormatException>(() => ResponseParser.Parse(body, scenario));
        Assert.Contains("probabilities", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ToRecord_NullProbabilityValue_ProducesSchemaOutcomeWithoutCrashing()
    {
        var scenario = ScenarioCatalog.All[0];
        var body = BuildBody(scenario, new JsonObject { [scenario.Situation.Options[0].Key] = null });
        var call = new CallResult(CallOutcome.Ok, 200, TimeSpan.FromMilliseconds(100), body);

        var record = ProbeRecords.ToRecord(0, "typesafe/jev-1.13", RequestVariant.Plain, scenario, 0, call);

        Assert.Equal(Outcomes.Schema, record.Outcome);
        Assert.NotNull(record.Error);
        Assert.Contains("probabilities", record.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void ResponseParser_NonNumericProbabilityValue_ThrowsFormatException()
    {
        var scenario = ScenarioCatalog.All[0];
        var body = BuildBody(scenario, new JsonObject { [scenario.Situation.Options[0].Key] = "high" });

        Assert.Throws<FormatException>(() => ResponseParser.Parse(body, scenario));
    }

    [Fact]
    public void ReportOnly_CorruptedLine_ReportsLineNumberWritesPartialSummaryAndReturnsNonZero()
    {
        var scenario = ScenarioCatalog.All[0];
        var results = Path.Combine(_directory, "results.jsonl");
        var summary = Path.Combine(_directory, "summary.md");
        var valid = JsonSerializer.Serialize(SampleRecord(0, scenario), ProbeJson.Lines);
        File.WriteAllLines(results, [valid, "{truncated"]);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exitCode = ReportOnlyRunner.Run(results, summary, stdout, stderr);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("Строка 2 повреждена", stderr.ToString(), StringComparison.Ordinal);
        Assert.True(File.Exists(summary));
        Assert.Contains("Запросов: 1", File.ReadAllText(summary), StringComparison.Ordinal);
    }

    [Fact]
    public void ReportOnly_ValidFile_WritesSummaryAndReturnsZero()
    {
        var scenario = ScenarioCatalog.All[0];
        var results = Path.Combine(_directory, "results.jsonl");
        var summary = Path.Combine(_directory, "summary.md");
        var valid = JsonSerializer.Serialize(SampleRecord(0, scenario), ProbeJson.Lines);
        File.WriteAllText(results, valid + "\n");

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exitCode = ReportOnlyRunner.Run(results, summary, stdout, stderr);

        Assert.Equal(0, exitCode);
        Assert.True(File.Exists(summary));
        Assert.Contains("Запросов: 1", File.ReadAllText(summary), StringComparison.Ordinal);
        Assert.Equal(string.Empty, stderr.ToString());
    }

    [Fact]
    public void ReportOnly_MissingFile_ReturnsNonZero()
    {
        var missing = Path.Combine(_directory, "missing.jsonl");
        var summary = Path.Combine(_directory, "summary.md");
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exitCode = ReportOnlyRunner.Run(missing, summary, stdout, stderr);

        Assert.NotEqual(0, exitCode);
        Assert.False(File.Exists(summary));
    }

    private static string BuildBody(Scenario scenario, JsonNode probabilities)
    {
        var choice = scenario.Situation.Options[0].Key;
        var answers = new JsonObject
        {
            [RequestBuilder.IntentQuestion] = new JsonObject
            {
                ["type"] = "choice",
                ["choice"] = choice,
                ["confidence"] = 0.7,
                ["probabilities"] = probabilities,
            },
        };
        if (scenario.Situation.UnusualEvent is not null)
        {
            answers[RequestBuilder.ReactQuestion] = new JsonObject { ["type"] = "noul", ["noul"] = 0.2 };
        }

        if (scenario.Situation.SignificantEvent is not null)
        {
            answers[RequestBuilder.RememberQuestion] = new JsonObject { ["type"] = "score", ["score"] = 0.3 };
        }

        return new JsonObject { ["answers"] = answers }.ToJsonString();
    }

    private static ProbeRecord SampleRecord(int index, Scenario scenario) => new()
    {
        Index = index,
        Model = "typesafe/jev-1.13",
        Variant = "plain",
        Archetype = scenario.Archetype.Key,
        Situation = scenario.Situation.Key,
        Repetition = 0,
        Outcome = Outcomes.Ok,
        HttpStatus = 200,
        LatencyMs = 95,
        Choice = scenario.Situation.Options[0].Key,
    };
}
