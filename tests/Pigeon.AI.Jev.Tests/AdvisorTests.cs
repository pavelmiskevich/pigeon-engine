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
}
