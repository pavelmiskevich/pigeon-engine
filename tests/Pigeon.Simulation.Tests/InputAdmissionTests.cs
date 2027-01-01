using Pigeon.Core;
using Pigeon.World.Abstractions;

namespace Pigeon.Simulation.Tests;

public sealed class InputAdmissionTests
{
    private sealed record Unsupported : InputEvent;

    [Fact]
    public void InvalidInputsNeverEnterTheQueue()
    {
        var sim = new PigeonSimulation(32, SimulationOptions.Desktop);
        sim.Submit(new UserPoked());
        Assert.Throws<ArgumentException>(() => sim.Submit(new Unsupported()));
        Assert.Throws<ArgumentException>(() => sim.Submit(new FootingLost((DisplacementReason)999)));
        Assert.Throws<ArgumentException>(() => sim.Submit(new ActionFinished((IntentKind)999, 0, ActionOutcome.Completed)));
        Assert.Throws<ArgumentException>(() => sim.Submit(new ActionFinished(IntentKind.Rest, 0, (ActionOutcome)999)));
        Assert.Throws<ArgumentException>(() => sim.Submit(new ActionFinished(IntentKind.Rest, 0, ActionOutcome.Failed, (ActionFailure)999)));
        sim.RunTicks(1);
        Assert.IsType<UserPoked>(Assert.Single(sim.Journal).Event);
    }

    [Fact]
    public void Replay_RejectsInvalidOrUnsupportedJournalEntriesBeforeApplyingTick()
    {
        JournalEntry[] invalidReason =
        [
            new(1, new UserPoked()),
            new(1, new FootingLost((DisplacementReason)999)),
        ];

        Assert.Throws<ArgumentException>(() => PigeonSimulation.Replay(32, SimulationOptions.Desktop, invalidReason, 1));
        Assert.Throws<ArgumentException>(() => PigeonSimulation.Replay(32, SimulationOptions.Desktop, [new(1, new Unsupported())], 1));
    }

    [Fact]
    public void ReplayFrom_RejectsInvalidTailEntries()
    {
        var snapshot = new PigeonSimulation(32, SimulationOptions.Desktop).CreateSnapshot();

        Assert.Throws<ArgumentException>(() => PigeonSimulation.ReplayFrom(
            snapshot,
            [new(1, new FootingLost((DisplacementReason)999))],
            1));
        Assert.Throws<ArgumentException>(() => PigeonSimulation.ReplayFrom(
            snapshot,
            [new(1, new Unsupported())],
            1));
    }

    [Fact]
    public void Restore_RejectsInvalidPendingEntries()
    {
        var snapshot = new PigeonSimulation(32, SimulationOptions.Desktop).CreateSnapshot();

        Assert.Throws<ArgumentException>(() => PigeonSimulation.Restore(
            snapshot with { Pending = [new(1, new FootingLost((DisplacementReason)999))] }));
        Assert.Throws<ArgumentException>(() => PigeonSimulation.Restore(
            snapshot with { Pending = [new(1, new Unsupported())] }));
    }
}
