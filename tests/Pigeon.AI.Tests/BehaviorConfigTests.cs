using Pigeon.AI.Behavior;
using Pigeon.Core;
using Pigeon.World.Abstractions;

namespace Pigeon.AI.Tests;

/// <summary>Каталог намерений в JSON (ТЗ §9.2).</summary>
public sealed class BehaviorConfigTests
{
    private const string Minimal = """
        {
          "selection": { "topK": 3, "delta": 0.1, "momentum": 0.25, "travelCostScaleSeconds": 60 },
          "intents": {
            "wander": {
              "considerations": [ { "curve": "constant", "value": 0.3 } ],
              "durationSeconds": [10, 20]
            }
          }
        }
        """;

    [Fact]
    public void DefaultConfig_DescribesAllIntentsOfMvp1()
    {
        var config = BehaviorConfig.Default;

        Assert.Empty(config.Problems());
        Assert.Equal(Enum.GetValues<IntentKind>(), config.Intents.Select(i => i.Kind));
        Assert.Equal(3, config.TopK);
        Assert.Equal(0.1, config.Delta);
        Assert.False(config.Find(IntentKind.Rest)!.HasTarget);
        Assert.Equal([AffordanceKind.AttentionTarget], config.Find(IntentKind.SeekAttention)!.Targets);
    }

    [Fact]
    public void Parse_ReadsDurationsCooldownsNeedsAndDefaults()
    {
        var wander = BehaviorConfigJson.Parse(Minimal).Find(IntentKind.Wander)!;

        Assert.Equal(TimeSpan.FromSeconds(10), wander.MinDuration);
        Assert.Equal(TimeSpan.FromSeconds(20), wander.MaxDuration);
        Assert.Equal(TimeSpan.Zero, wander.Cooldown);
        Assert.Equal(NeedEffects.Active, wander.Needs);
        Assert.Empty(wander.TraitWeights);
        Assert.Equal(ResponseCurve.Constant(0.3), wander.Considerations.Single().Curve);
    }

    [Fact]
    public void Parse_IgnoresTheOrderOfIntentsAndTraits()
    {
        const string a = """
            { "selection": { "topK": 2, "delta": 0.1, "momentum": 0, "travelCostScaleSeconds": 30 },
              "intents": {
                "rest":   { "considerations": [ { "input": "need.fatigue", "curve": "linear" } ], "durationSeconds": [1, 2],
                            "traits": { "energy": -0.3, "calmness": 0.2 } },
                "wander": { "considerations": [ { "curve": "constant", "value": 0.3 } ], "durationSeconds": [1, 2] } } }
            """;
        const string b = """
            { "selection": { "topK": 2, "delta": 0.1, "momentum": 0, "travelCostScaleSeconds": 30 },
              "intents": {
                "wander": { "considerations": [ { "curve": "constant", "value": 0.3 } ], "durationSeconds": [1, 2] },
                "rest":   { "considerations": [ { "input": "need.fatigue", "curve": "linear" } ], "durationSeconds": [1, 2],
                            "traits": { "calmness": 0.2, "energy": -0.3 } } } }
            """;

        var first = BehaviorConfigJson.Parse(a);
        var second = BehaviorConfigJson.Parse(b);

        Assert.Equal(first.Intents.Select(i => i.Kind), second.Intents.Select(i => i.Kind));
        Assert.Equal(first.Find(IntentKind.Rest)!.TraitWeights, second.Find(IntentKind.Rest)!.TraitWeights);
    }

    [Fact]
    public void Parse_ListsEveryProblemAtOnce()
    {
        const string broken = """
            {
              "selection": { "topK": 0, "delta": 1.5, "momentum": 0.25, "travelCostScaleSeconds": 60 },
              "intents": {
                "fly": { "considerations": [ { "curve": "constant" } ], "durationSeconds": [1, 2] },
                "rest": {
                  "considerations": [
                    { "input": "need.hunger", "curve": "linear" },
                    { "input": "target.risk", "curve": "linear" },
                    { "input": "need.fatigue", "curve": "wobble" }
                  ],
                  "traits": { "greed": 0.5 },
                  "durationSeconds": [5, 1]
                }
              }
            }
            """;

        var error = Assert.Throws<BehaviorConfigException>(() => BehaviorConfigJson.Parse(broken));

        Assert.Contains(error.Problems, p => p.Contains("«fly»", StringComparison.Ordinal));
        Assert.Contains(error.Problems, p => p.Contains("«need.hunger»", StringComparison.Ordinal));
        Assert.Contains(error.Problems, p => p.Contains("«wobble»", StringComparison.Ordinal));
        Assert.Contains(error.Problems, p => p.Contains("«greed»", StringComparison.Ordinal));
        Assert.Contains(error.Problems, p => p.Contains("требует цели", StringComparison.Ordinal));
        Assert.Contains(error.Problems, p => p.Contains("длительность", StringComparison.Ordinal));
        Assert.Contains(error.Problems, p => p.StartsWith("topK", StringComparison.Ordinal));
        Assert.Contains(error.Problems, p => p.StartsWith("delta", StringComparison.Ordinal));
    }

    [Fact]
    public void DefaultConfig_CountsVisitsForTargetedIntentsButNotForFlight()
    {
        var config = BehaviorConfig.Default;

        Assert.Equal(
            [IntentKind.Explore, IntentKind.Observe, IntentKind.SeekAttention, IntentKind.FollowTarget, IntentKind.Play, IntentKind.Relocate],
            config.Intents.Where(i => i.VisitsTarget).Select(i => i.Kind));
        Assert.False(config.Find(IntentKind.Flee)!.VisitsTarget);
        Assert.False(BehaviorConfigJson.Parse(Minimal).Find(IntentKind.Wander)!.VisitsTarget);
    }

    [Fact]
    public void DefaultConfig_WeighsNoveltyForExploreAndRelocateOnly()
    {
        var config = BehaviorConfig.Default;

        Assert.Equal(
            [IntentKind.Explore, IntentKind.Relocate],
            config.Intents.Where(i => i.NoveltyWeight != 0).Select(i => i.Kind));
        Assert.Equal(0.25, config.Find(IntentKind.Relocate)!.NoveltyWeight);
        Assert.Equal(0.25, config.Find(IntentKind.Explore)!.NoveltyWeight);
    }

    [Theory]
    [InlineData("territoryZone", -0.1)]
    [InlineData("territoryZone", 0.95)]
    [InlineData(null, 0.25)]
    public void NoveltyWeight_IsValidated(string? target, double weight)
    {
        var targets = target is null ? "" : $"\"targets\": [\"{target}\"], ";
        var json = $$"""
            { "selection": { "topK": 3, "delta": 0.1, "momentum": 0.25, "travelCostScaleSeconds": 60 },
              "intents": { "relocate": { {{targets}}"novelty": {{weight.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
                "considerations": [ { "curve": "constant", "value": 0.3 } ], "durationSeconds": [10, 20] } } }
            """;

        var error = Assert.Throws<BehaviorConfigException>(() => BehaviorConfigJson.Parse(json));

        Assert.Contains(error.Problems, p => p.Contains("novelty", StringComparison.Ordinal));
    }

    [Fact]
    public void DefaultConfig_AttachesOnlyRelocateToHome()
    {
        var config = BehaviorConfig.Default;

        Assert.Equal([IntentKind.Relocate], config.Intents.Where(i => i.HomeAttachmentWeight != 0).Select(i => i.Kind));
        Assert.Equal(0.3, config.Find(IntentKind.Relocate)!.HomeAttachmentWeight);
    }

    [Theory]
    [InlineData("territoryZone", -0.1)]
    [InlineData("territoryZone", 0.95)]
    [InlineData(null, 0.3)]
    public void HomeAttachmentWeight_IsValidated(string? target, double weight)
    {
        var targets = target is null ? "" : $"\"targets\": [\"{target}\"], ";
        var json = $$"""
            { "selection": { "topK": 3, "delta": 0.1, "momentum": 0.25, "travelCostScaleSeconds": 60 },
              "intents": { "relocate": { {{targets}}"homeAttachment": {{weight.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
                "considerations": [ { "curve": "constant", "value": 0.3 } ], "durationSeconds": [10, 20] } } }
            """;

        var error = Assert.Throws<BehaviorConfigException>(() => BehaviorConfigJson.Parse(json));

        Assert.Contains(error.Problems, p => p.Contains("homeAttachment", StringComparison.Ordinal));
    }

    [Fact]
    public void DefaultConfig_QuietIntentsAreRestSleepAndGroom()
    {
        Assert.Equal(
            [IntentKind.Rest, IntentKind.Sleep, IntentKind.Groom],
            BehaviorConfig.Default.Intents.Where(i => i.AllowedInQuiet).Select(i => i.Kind));
    }

    [Fact]
    public void VisitsTarget_NeedsATarget()
    {
        var json = Minimal.Replace("\"durationSeconds\": [10, 20]", "\"durationSeconds\": [10, 20], \"visitsTarget\": true", StringComparison.Ordinal);

        var error = Assert.Throws<BehaviorConfigException>(() => BehaviorConfigJson.Parse(json));

        Assert.Contains(error.Problems, p => p.Contains("visitsTarget", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{ "selection": { "topK": 3, "delta": 0.1, "momentum": 0, "travelCostScaleSeconds": 60, "topk": 2 }, "intents": {} }""")]
    [InlineData("""{ "selection": { "topK": 3, "delta": 0.1, "momentum": 0, "travelCostScaleSeconds": 60 }, "intents": { "Wander": {} } }""")]
    [InlineData("""{ "intents": {} }""")]
    [InlineData("""не JSON""")]
    public void Parse_RejectsTyposAndBrokenFiles(string json)
    {
        Assert.Throws<BehaviorConfigException>(() => BehaviorConfigJson.Parse(json));
    }

    [Theory]
    [InlineData("""{"selection":{"topK":1,"delta":0.1,"momentum":0,"travelCostScaleSeconds":10},"intents":{"wander":null}}""")]
    [InlineData("""{"selection":{"topK":1,"delta":0.1,"momentum":0,"travelCostScaleSeconds":10},"intents":{"wander":{"considerations":[null],"durationSeconds":[1,2]}}}""")]
    public void Parse_RejectsNullIntentAndNullConsiderationWithBehaviorConfigException(string json)
    {
        Assert.Throws<BehaviorConfigException>(() => BehaviorConfigJson.Parse(json));
    }

    [Fact]
    public void Problems_RejectsNaNMoodWeightsAndUndefinedEnums()
    {
        var baseIntent = BehaviorConfig.Default.Intents[0];
        var withNaNArousal = BehaviorConfig.Default with { Intents = [baseIntent with { ArousalWeight = double.NaN }] };
        var withNaNValence = BehaviorConfig.Default with { Intents = [baseIntent with { ValenceWeight = double.NaN }] };
        var withBadInput = BehaviorConfig.Default with
        {
            Intents = [baseIntent with { Considerations = [new Consideration((ConsiderationInput)99, ResponseCurve.Constant(0.5))] }],
        };
        var withBadTrait = BehaviorConfig.Default with
        {
            Intents = [baseIntent with { TraitWeights = [KeyValuePair.Create((TraitKind)99, 0.2)] }],
        };
        var withBadTarget = BehaviorConfig.Default with
        {
            Intents = [baseIntent with { Targets = [(AffordanceKind)99] }],
        };

        Assert.Contains(withNaNArousal.Problems(), p => p.Contains("настроения", StringComparison.Ordinal));
        Assert.Contains(withNaNValence.Problems(), p => p.Contains("настроения", StringComparison.Ordinal));
        Assert.Contains(withBadInput.Problems(), p => p.Contains("неизвестный вход", StringComparison.Ordinal));
        Assert.Contains(withBadTrait.Problems(), p => p.Contains("неизвестный трейт", StringComparison.Ordinal));
        Assert.Contains(withBadTarget.Problems(), p => p.Contains("неизвестный тип цели", StringComparison.Ordinal));
    }
}
