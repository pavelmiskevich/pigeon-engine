namespace Pigeon.Simulation.Tests;

public sealed class FixedStepSchedulerTests
{
    private static readonly SimulationOptions Options = new(TimeSpan.FromMilliseconds(100), 5, 10);

    [Fact]
    public void Advance_RunsWholeStepsAndKeepsTheRemainder()
    {
        var scheduler = new FixedStepScheduler(Options);

        var first = scheduler.Advance(TimeSpan.FromMilliseconds(250));
        var second = scheduler.Advance(TimeSpan.FromMilliseconds(60));

        Assert.Equal(new AdvanceResult(2, 0, 0.5), first);
        Assert.Equal(1, second.TicksToRun);
        Assert.Equal(0.1, second.Alpha, 9);
    }

    [Fact]
    public void Advance_ClampsLongPausesAndReportsDroppedTicks()
    {
        var scheduler = new FixedStepScheduler(Options);

        var result = scheduler.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal(5, result.TicksToRun);
        Assert.Equal(15, result.TicksDropped);
        Assert.Equal(0.0, result.Alpha);
    }

    [Fact]
    public void Advance_RejectsNegativeDelta()
    {
        var scheduler = new FixedStepScheduler(Options);

        Assert.Throws<ArgumentOutOfRangeException>(() => scheduler.Advance(TimeSpan.FromTicks(-1)));
    }

    /// <summary>
    /// Граничный случай публичного API (#107): каждый интервал допустим, но их сумма не влезает
    /// в <see cref="long"/> — число тиков уходило отрицательным.
    /// </summary>
    [Fact]
    public void Advance_SumsDeltasWithoutOverflow()
    {
        var options = SimulationOptions.Desktop;
        var scheduler = new FixedStepScheduler(options);

        scheduler.Advance(TimeSpan.FromTicks(1));
        var result = scheduler.Advance(TimeSpan.MaxValue);

        Int128 total = (Int128)TimeSpan.MaxValue.Ticks + 1;
        Assert.Equal(options.MaxTicksPerAdvance, result.TicksToRun);
        Assert.Equal((long)(total / options.Step.Ticks - options.MaxTicksPerAdvance), result.TicksDropped);
        Assert.True(result.Alpha >= 0 && result.Alpha < 1, $"Доля шага вне 0..1: {result.Alpha}");
        Assert.True(scheduler.Accumulated < options.Step, $"Остаток не меньше шага: {scheduler.Accumulated}");
    }

    /// <summary>После гигантского кадра обычный кадр должен сосчитать ровно свой шаг и вернуть тот же остаток.</summary>
    [Fact]
    public void Advance_KeepsTheRemainderAfterAHugeFrame()
    {
        var options = SimulationOptions.Desktop;
        var scheduler = new FixedStepScheduler(options);
        scheduler.Advance(TimeSpan.FromTicks(1));
        scheduler.Advance(TimeSpan.MaxValue);
        var remainder = scheduler.Accumulated;

        var next = scheduler.Advance(options.Step);

        Assert.Equal(1, next.TicksToRun);
        Assert.Equal(remainder, scheduler.Accumulated);
    }

    [Fact]
    public void Options_AreValidated()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FixedStepScheduler(Options with { Step = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FixedStepScheduler(Options with { MaxTicksPerAdvance = 0 }));
    }
}
