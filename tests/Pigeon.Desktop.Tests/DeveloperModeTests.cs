using Pigeon.AI;
using Pigeon.Core;
using Pigeon.Simulation;

namespace Pigeon.Desktop.Tests;

public sealed class DeveloperModeTests
{
    [Fact]
    public void ScoresReport_HandlesMissingEmptyAndFallbackDecisions()
    {
        Assert.Equal("Ожидание первого решения…", DeveloperReport.Scores(null));

        var empty = new Decision(new ScoredOption(IntentKind.Wander, null, 0, []), false, DecisionTrigger.Periodic, []) { Scores = [] };
        Assert.Contains("Wander", DeveloperReport.Scores(empty), StringComparison.Ordinal);

        var zeroOption = new ScoredOption(IntentKind.Rest, null, 0, [new DecisionFactor("need.fatigue", 0)]);
        var fallback = new Decision(new ScoredOption(IntentKind.Wander, null, 0, []), false, DecisionTrigger.Periodic, [])
        {
            Scores = [zeroOption],
        };
        var report = DeveloperReport.Scores(fallback);
        Assert.Contains("● Wander", report, StringComparison.Ordinal);
        Assert.Contains("○ Rest", report, StringComparison.Ordinal);
    }

    [Fact]
    public void ChangingRateBetweenFrames_PreservesElapsedFractions()
    {
        var real = new Common.Time.ManualClock();
        var clock = new SimulationClock(real);
        real.Advance(TimeSpan.FromTicks(3));
        clock.ChangeSpeed(4);
        real.Advance(TimeSpan.FromTicks(10));
        clock.ChangeSpeed(2);
        real.Advance(TimeSpan.FromTicks(7));
        clock.ChangeSpeed(1);
        real.Advance(TimeSpan.FromTicks(5));
        Assert.Equal(TimeSpan.FromTicks(62), clock.Elapsed);
        Assert.Equal(TimeSpan.FromTicks(25), real.Elapsed);
        Assert.Throws<ArgumentOutOfRangeException>(() => clock.ChangeSpeed(0));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void FasterClockAndInspection_ProduceSameStateAtSameTick(int rate)
    {
        var real = new Common.Time.ManualClock();
        var clock = new SimulationClock(real);
        var observed = new PigeonSimulation(17, SimulationOptions.Desktop);
        var expected = new PigeonSimulation(17, SimulationOptions.Desktop);
        var driver = new SimulationDriver(clock, observed);
        clock.ChangeSpeed(rate);
        for (var i = 0; i < 120; i++)
        {
            real.Advance(TimeSpan.FromMilliseconds(250));
            driver.Pump();
            for (var j = 0; j < rate; j++)
            {
                expected.Advance(TimeSpan.FromMilliseconds(250));
            }

            Assert.Contains(observed.Pigeon.Intent.ToString(), DeveloperReport.State(observed, rate), StringComparison.Ordinal);
            var report = DeveloperReport.Scores(observed.LastDecision);
            if (observed.LastDecision is { } decision)
            {
                foreach (var option in decision.Scores)
                {
                    Assert.Contains(option.Intent.ToString(), report, StringComparison.Ordinal);
                    foreach (var factor in option.LeadingFactors())
                    {
                        Assert.Contains(factor.Key, report, StringComparison.Ordinal);
                    }
                }
            }
        }

        Assert.NotNull(observed.LastDecision);
        Assert.NotEmpty(observed.LastDecision.Scores);
        Assert.Equal(expected.Tick, observed.Tick);
        Assert.Equal(expected.ComputeStateHash(), observed.ComputeStateHash());
    }
}
