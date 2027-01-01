using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pigeon.JevProbe;

namespace Pigeon.JevProbe.Tests;

public sealed class JevProbeResilienceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "pigeon-jevprobe-tests-" + Guid.NewGuid().ToString("N"));

    public JevProbeResilienceTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("301")]
    [InlineData("abc")]
    public void Parse_RejectsInvalidTimeouts(string timeout)
    {
        var ex = Assert.Throws<ArgumentException>(() => ProbeOptions.Parse(["--timeout", timeout]));
        Assert.Contains("--timeout", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1", 1.0)]
    [InlineData("15.5", 15.5)]
    [InlineData("300", 300.0)]
    public void Parse_AcceptsValidTimeout(string raw, double expectedSeconds)
    {
        var options = ProbeOptions.Parse(["--timeout", raw]);
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), options.Timeout);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task DecisionsClient_NonPositiveTimeout_ThrowsArgumentOutOfRange(int seconds)
    {
        using var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        using var client = new DecisionsClient("test-key", handler);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.SendAsync(new JsonObject(), TimeSpan.FromSeconds(seconds), CancellationToken.None));
    }

    [Fact]
    public void ReportOnly_MissingFile_ReturnsTwoAndPrintsError()
    {
        var missing = Path.Combine(_directory, "missing.jsonl");
        var summary = Path.Combine(_directory, "summary.md");
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exitCode = ProbeRunner.RunReportOnly(missing, summary, stdout, stderr);

        Assert.Equal(2, exitCode);
        Assert.False(File.Exists(summary));
        Assert.Contains("не найден", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ReportOnly_CorruptedAndNullLines_SkipsBadLinesWritesPartialSummaryAndReturnsNonZero()
    {
        var scenario = ScenarioCatalog.All[0];
        var results = Path.Combine(_directory, "results.jsonl");
        var summary = Path.Combine(_directory, "nested", "summary.md");
        var first = JsonSerializer.Serialize(SampleRecord(0, scenario), ProbeJson.Lines);
        var second = JsonSerializer.Serialize(SampleRecord(1, scenario), ProbeJson.Lines);
        File.WriteAllLines(results, [first, "{broken-json", "null", second]);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exitCode = ProbeRunner.RunReportOnly(results, summary, stdout, stderr);

        Assert.Equal(1, exitCode);
        Assert.True(File.Exists(summary));
        Assert.Contains("Запросов: 2", File.ReadAllText(summary), StringComparison.Ordinal);
        var err = stderr.ToString();
        Assert.Contains("Строка 2", err, StringComparison.Ordinal);
        Assert.Contains("Строка 3", err, StringComparison.Ordinal);
        Assert.Contains("Пропущено повреждённых строк: 2", err, StringComparison.Ordinal);
    }

    [Fact]
    public void ReportOnly_ValidFile_WritesSummaryAndReturnsZero()
    {
        var scenario = ScenarioCatalog.All[0];
        var results = Path.Combine(_directory, "results.jsonl");
        var summary = Path.Combine(_directory, "summary.md");
        var line = JsonSerializer.Serialize(SampleRecord(0, scenario), ProbeJson.Lines);
        File.WriteAllText(results, line + "\n");

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exitCode = ProbeRunner.RunReportOnly(results, summary, stdout, stderr);

        Assert.Equal(0, exitCode);
        Assert.True(File.Exists(summary));
        Assert.Contains("Запросов: 1", File.ReadAllText(summary), StringComparison.Ordinal);
        Assert.Equal(string.Empty, stderr.ToString());
    }

    [Fact]
    public async Task RunProbeAsync_CancellationMidRun_SkipsErrorProbesWritesPartialSummaryAndReturns130()
    {
        var scenario = ScenarioCatalog.All[0];
        var options = ProbeOptions.Parse(["--out", _directory, "--models", "typesafe/jev-1.13,typesafe/jev-1.14", "--variants", "plain", "--repeat", "1", "--limit", "1"]);
        var results = Path.Combine(_directory, "results.jsonl");
        var summary = Path.Combine(_directory, "summary.md");
        var fixtures = new FixtureWriter(Path.Combine(_directory, "fixtures"), s => s);

        using var cts = new CancellationTokenSource();
        var calls = 0;
        var unauthorizedCalled = false;
        using var handler = new StubHandler((_, _) =>
        {
            calls++;
            if (calls == 1)
            {
                return Task.FromResult(OkResponse(scenario));
            }

            cts.Cancel();
            throw new TaskCanceledException("canceled mid-run");
        });
        using var client = new DecisionsClient("test-key", handler);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exitCode = await ProbeRunner.RunProbeAsync(
            options,
            [scenario],
            client,
            results,
            summary,
            fixtures,
            cts.Token,
            stdout,
            stderr,
            _ =>
            {
                unauthorizedCalled = true;
                return new DecisionsClient("bad-key", handler);
            });

        Assert.Equal(130, exitCode);
        Assert.Equal(2, calls);
        Assert.False(unauthorizedCalled);
        Assert.True(File.Exists(summary));
        Assert.Contains("Запросов: 1", File.ReadAllText(summary), StringComparison.Ordinal);
        var lines = File.ReadAllLines(results).Where(l => l.Length > 0).ToList();
        Assert.Single(lines);
        Assert.Contains("Замер прерван", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunProbeAsync_CancellationBetweenRequests_SkipsErrorProbesAndWritesSummary()
    {
        var scenario = ScenarioCatalog.All[0];
        var options = ProbeOptions.Parse(["--out", _directory, "--models", "typesafe/jev-1.13,typesafe/jev-1.14", "--variants", "plain", "--repeat", "1", "--limit", "1"]);
        var results = Path.Combine(_directory, "results.jsonl");
        var summary = Path.Combine(_directory, "summary.md");
        var fixtures = new FixtureWriter(Path.Combine(_directory, "fixtures"), s => s);

        using var cts = new CancellationTokenSource();
        var calls = 0;
        var unauthorizedCalled = false;
        using var handler = new StubHandler((_, _) =>
        {
            calls++;
            cts.Cancel();
            return Task.FromResult(OkResponse(scenario));
        });
        using var client = new DecisionsClient("test-key", handler);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exitCode = await ProbeRunner.RunProbeAsync(
            options,
            [scenario],
            client,
            results,
            summary,
            fixtures,
            cts.Token,
            stdout,
            stderr,
            _ =>
            {
                unauthorizedCalled = true;
                return new DecisionsClient("bad-key", handler);
            });

        Assert.Equal(130, exitCode);
        Assert.Equal(1, calls);
        Assert.False(unauthorizedCalled);
        Assert.True(File.Exists(summary));
        Assert.Contains("Запросов: 1", File.ReadAllText(summary), StringComparison.Ordinal);
        Assert.Contains("Замер прерван", stderr.ToString(), StringComparison.Ordinal);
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
        LatencyMs = 120,
        Choice = scenario.Situation.Options[0].Key,
    };

    private static HttpResponseMessage OkResponse(Scenario scenario)
    {
        var choice = scenario.Situation.Options[0].Key;
        var answers = new JsonObject
        {
            [RequestBuilder.IntentQuestion] = new JsonObject
            {
                ["type"] = "choice",
                ["choice"] = choice,
                ["confidence"] = 0.8,
                ["probabilities"] = new JsonObject { [choice] = 1.0 },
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

        var body = new JsonObject
        {
            ["model"] = "typesafe/jev-1.13-snapshot",
            ["answers"] = answers,
            ["usage"] = new JsonObject { ["input_tokens"] = 100, ["cost"] = 0.0001 },
        }.ToJsonString();

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }
}
