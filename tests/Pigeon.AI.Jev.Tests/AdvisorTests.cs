using System.Text.Json;
using Pigeon.Core;

namespace Pigeon.AI.Jev.Tests;

public sealed class AdvisorTests
{
    private static readonly DecisionRequest Request = new(5, MoodLabel.Content, default,
        [new("rest", IntentKind.Rest, null, 2), new("observe", IntentKind.Observe, new AffordanceId(13), 1)]);

    private static readonly ScoredOption[] Current =
        [new(IntentKind.Observe, new AffordanceId(13), 1, []), new(IntentKind.Rest, null, 2, [])];

    [Fact]
    public void BothModelVersionsAndEveryErrorFixture_AreParsedOffline()
    {
        var ok = 0;
        var errors = 0;
        foreach (var path in Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "Jev"), "*.json", SearchOption.AllDirectories))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            var response = root.GetProperty("response");
            if (root.GetProperty("http_status").GetInt32() != 200)
            {
                var rejected = JevAdvisor.Parse(response, 7, []);
                Assert.Equal(AdvisorReason.Invalid, rejected.Reason);
                Assert.Null(rejected.ModelSnapshot);
                errors++;
                continue;
            }

            var keys = root.GetProperty("request").GetProperty("questions").GetProperty("intent")
                .GetProperty("criteria").EnumerateObject().Select(k => k.Name).Reverse().ToArray();
            var result = JevAdvisor.Parse(response, 7, keys);
            Assert.Equal(AdvisorReason.Chose, result.Reason);
            var intent = response.GetProperty("answers").GetProperty("intent");
            Assert.Equal(intent.GetProperty("choice").GetString(), keys[result.Index]);
            Assert.Equal(response.GetProperty("model").GetString(), result.ModelSnapshot);
            Assert.Equal(7, result.ContextVersion);
            Assert.Equal(keys.Select(k => intent.GetProperty("probabilities").GetProperty(k).GetDouble()), result.Probabilities);
            ok++;
        }

        Assert.True(ok >= 20);
        Assert.True(errors >= 4);
    }

    [Fact]
    public async Task RemoteAdvisor_RequiresConsentAndKey_AndNeverSendsTargetIds()
    {
        var calls = 0;
        var advisor = new JevAdvisor((payload, _) =>
        {
            calls++;
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            Assert.Equal(JevAdvisor.Model, root.GetProperty("model").GetString());
            Assert.DoesNotContain("13", payload, StringComparison.Ordinal);
            Assert.Equal(0.5, root.GetProperty("state").GetProperty("instinct").GetProperty("observe").GetDouble());
            return Task.FromResult(JsonDocument.Parse("""
                {"model":"typesafe/jev-1.14-20261014","answers":{"intent":{"type":"choice","choice":"rest",
                "probabilities":{"observe":0.25,"rest":0.75},"confidence":0.6}}}
                """).RootElement.Clone());
        });

        foreach (var (consent, key) in new[] { (false, false), (true, false), (false, true) })
        {
            Assert.Equal(AdvisorReason.Abstain, (await AdvisorSession.AskAsync(advisor, Request, consent, key, TestContext.Current.CancellationToken)).Reason);
        }

        Assert.Equal(0, calls);
        var result = await AdvisorSession.AskAsync(advisor, Request, true, true, TestContext.Current.CancellationToken);
        Assert.Equal(1, calls);
        Assert.Equal(0.75, result.Probabilities![0]);
    }

    [Fact]
    public async Task TimeoutDoesNotWaitForIgnoringTransport()
    {
        var advisor = new JevAdvisor((_, _) => new TaskCompletionSource<JsonElement>().Task);
        var answer = await AdvisorSession.AskAsync(advisor, Request, true, true, TestContext.Current.CancellationToken);
        Assert.Equal(AdvisorReason.Timeout, answer.Reason);
    }

    [Fact]
    public async Task MixingMatchesByTargetAndChecksLifetimeAndConfidence()
    {
        var answer = await AdvisorSession.AskAsync(new SimulatedDecisionAdvisor(), Request, cancellationToken: TestContext.Current.CancellationToken);
        var advice = Advice.Evaluate(Request, answer, TimeSpan.FromSeconds(5));
        var mixed = advice.Mix(Current);
        Assert.Equal(2 * (0.001 + (2.0 / 3)), mixed[1].Score, 12);
        Assert.Equal(0.001 + (1.0 / 3), mixed[0].Score, 12);
        var lost = new[] { Current[0] with { Target = null }, Current[1] };
        Assert.Same(lost, advice.Mix(lost));
        Assert.Same(Current, Advice.Evaluate(Request, answer, TimeSpan.FromSeconds(5.01)).Mix(Current));
        Assert.Same(Current, Advice.Evaluate(Request, answer, TimeSpan.Zero, threshold: 0.99).Mix(Current));
        Assert.Same(Current, Advice.Evaluate(Request, answer with { ContextVersion = 6 }, TimeSpan.Zero).Mix(Current));
        Assert.Same(Current, Advice.Evaluate(Request, answer with { Probabilities = [double.NaN, 1] }, TimeSpan.Zero).Mix(Current));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"rest":1,"observe":null}""")]
    [InlineData("""{"rest":0.5,"unknown":0.5}""")]
    [InlineData("""{"rest":1,"observe":0,"extra":0}""")]
    [InlineData("""{"rest":1,"observe":0,"rest":1}""")]
    public void BadDistributionIsRejected(string distribution)
    {
        using var doc = JsonDocument.Parse("""
            {"model":"typesafe/jev-1.14-20261014","answers":{"intent":{"type":"choice","choice":"rest",
            "confidence":0.5,"probabilities":
            """ + distribution + "}}}");
        Assert.Equal(AdvisorReason.Invalid, JevAdvisor.Parse(doc.RootElement, 3, ["rest", "observe"]).Reason);
    }

    [Fact]
    public void Advice_AcceptsNonJevModelInCore_AndEnforcesValueEqualityAndSnapshotForChose()
    {
        var a1 = new Advice(1, AdvisorReason.Chose, "ollama/llama3:8b", 0, 0.8,
            [new AdvisorVote(IntentKind.Rest, null, 1.0)], 1);
        var a2 = new Advice(1, AdvisorReason.Chose, "ollama/llama3:8b", 0, 0.8,
            [new AdvisorVote(IntentKind.Rest, null, 1.0)], 1);
        Assert.Equal(a1, a2);
        Assert.Equal(a1.GetHashCode(), a2.GetHashCode());

        Assert.Throws<ArgumentException>(() => new Advice(1, AdvisorReason.Chose, null, 0, 0.8,
            [new AdvisorVote(IntentKind.Rest, null, 1.0)], 1));

        using var nonJevDoc = JsonDocument.Parse("""
            {"model":"ollama/llama3:8b","answers":{"intent":{"type":"choice","choice":"rest",
            "confidence":0.8,"probabilities":{"rest":1,"observe":0}}}}
            """);
        Assert.Equal(AdvisorReason.Invalid, JevAdvisor.Parse(nonJevDoc.RootElement, 1, ["rest", "observe"]).Reason);
    }

    [Fact]
    public void AdviceEvaluate_RejectsUndefinedReason()
    {
        var result = Advice.Evaluate(Request, new AdvisorResult(5, (AdvisorReason)999), TimeSpan.Zero);
        Assert.Equal(AdvisorReason.Invalid, result.Reason);
    }

    [Fact]
    public async Task SimulatedAdvisor_RejectsNegativeAndNonFiniteUtilities()
    {
        var advisor = new SimulatedDecisionAdvisor();
        var negative = Request with { Options = [new("a", IntentKind.Rest, null, -1), new("b", IntentKind.Observe, null, 2)] };
        var infinite = Request with { Options = [new("a", IntentKind.Rest, null, double.PositiveInfinity), new("b", IntentKind.Observe, null, 1)] };

        Assert.Equal(AdvisorReason.Invalid, (await advisor.AdviseAsync(negative, TestContext.Current.CancellationToken)).Reason);
        Assert.Equal(AdvisorReason.Invalid, (await advisor.AdviseAsync(infinite, TestContext.Current.CancellationToken)).Reason);
    }

    [Fact]
    public async Task AdvisorSession_GuardsNullRequestAndNullTransportResponse()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => AdvisorSession.AskAsync(new SimulatedDecisionAdvisor(), null!, cancellationToken: TestContext.Current.CancellationToken));

        var nullTransport = new JevAdvisor((_, _) => Task.FromResult<JsonElement>(default));
        Assert.Equal(AdvisorReason.Invalid, (await AdvisorSession.AskAsync(nullTransport, Request, consent: true, hasKey: true, TestContext.Current.CancellationToken)).Reason);
    }

    [Fact]
    public async Task JevAdvisor_SerializesCamelCaseNeedsAndDistinctCriteriaForSameIntent()
    {
        string? captured = null;
        var advisor = new JevAdvisor((payload, _) =>
        {
            captured = payload;
            return Task.FromResult(JsonDocument.Parse("""
                {"model":"typesafe/jev-1.14-20261014","answers":{"intent":{"type":"choice","choice":"explore_a",
                "probabilities":{"explore_a":0.6,"explore_b":0.4},"confidence":0.6}}}
                """).RootElement.Clone());
        });

        var req = new DecisionRequest(1, MoodLabel.Playful, new Needs(0.2, 0.7, 0.1),
            [new("explore_a", IntentKind.Explore, new AffordanceId(101), 1),
             new("explore_b", IntentKind.Explore, new AffordanceId(202), 2)]);

        var result = await advisor.AdviseAsync(req, TestContext.Current.CancellationToken);
        Assert.Equal(AdvisorReason.Chose, result.Reason);
        Assert.NotNull(captured);
        using var doc = JsonDocument.Parse(captured);
        var needs = doc.RootElement.GetProperty("state").GetProperty("pigeon").GetProperty("needs");
        Assert.Equal(0.7, needs.GetProperty("boredom").GetDouble());
        Assert.Equal("Boredom", needs.GetProperty("dominant").GetString());
        var criteria = doc.RootElement.GetProperty("questions").GetProperty("intent").GetProperty("criteria");
        Assert.NotEqual(criteria.GetProperty("explore_a").GetString(), criteria.GetProperty("explore_b").GetString());
        Assert.DoesNotContain("101", captured, StringComparison.Ordinal);
        Assert.DoesNotContain("202", captured, StringComparison.Ordinal);
    }
}
