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
        sim.RunTicks(1);
        Assert.IsType<UserPoked>(Assert.Single(sim.Journal).Event);
    }
}
