using Pigeon.JevProbe;

namespace Pigeon.Architecture.Tests;

/// <summary>Проверки инструментов замера Jev (#126).</summary>
public sealed class JevProbeTests
{
    [Fact]
    public void AssertNoRawContext_DetectsEscapedWindowsPathAndQuotes()
    {
        var scenario = ScenarioCatalog.All.First(s => s.Situation.User.WindowTitle.Contains('\\', StringComparison.Ordinal));
        var cleanJson = RequestBuilder.Build("typesafe/jev-1.14", scenario, RequestVariant.Plain).ToJsonString();
        RequestBuilder.AssertNoRawContext(scenario, cleanJson);

        var leaked = RequestBuilder.Build("typesafe/jev-1.14", scenario, RequestVariant.Plain);
        leaked["state"]!["situation"]!["user"]!["leaked_title"] = scenario.Situation.User.WindowTitle;
        var leakedJson = leaked.ToJsonString();

        Assert.Throws<InvalidOperationException>(() => RequestBuilder.AssertNoRawContext(scenario, leakedJson));
    }

    [Fact]
    public void ResponseParser_NullOrInvalidProbability_ThrowsFormatException()
    {
        var scenario = ScenarioCatalog.All[0];
        var firstOption = scenario.Situation.Options[0].Key;
        var body = $$"""
            {
              "answers": {
                "intent": {
                  "type": "choice",
                  "choice": "{{firstOption}}",
                  "probabilities": { "{{firstOption}}": null }
                }
              }
            }
            """;

        Assert.Throws<FormatException>(() => ResponseParser.Parse(body, scenario));
    }

    [Fact]
    public void Report_WithZeroSuccessfulRequests_PrintsDashForMaxLatency()
    {
        var record = new ProbeRecord
        {
            Index = 0,
            Model = "typesafe/jev-1.14",
            Variant = "plain",
            Archetype = "balanced",
            Situation = "idle",
            Repetition = 0,
            Outcome = Outcomes.Timeout,
            HttpStatus = 0,
            LatencyMs = 15000,
            Error = "timeout",
        };

        var markdown = Report.Build([record]);
        var row = markdown.Split('\n').First(l => l.Contains("`typesafe/jev-1.14`", StringComparison.Ordinal));

        Assert.Contains("| — | — | — | — | — |", row, StringComparison.Ordinal);
    }
}
