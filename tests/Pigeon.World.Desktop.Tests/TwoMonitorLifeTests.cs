using Pigeon.Core;
using Pigeon.Simulation;
using Pigeon.World.Abstractions;
using Pigeon.World.Desktop.Locomotion;
using Pigeon.World.Desktop.Screen;

namespace Pigeon.World.Desktop.Tests;

/// <summary>
/// Голубь живёт на поверхностях двух мониторов с разным масштабом (M1.3, M1.5): симуляция,
/// Desktop World и локомоция на фейковом экране — так же, как их связывает хост.
/// </summary>
public sealed class TwoMonitorLifeTests
{
    private const long TicksPerHour = TwoMonitorHost.TicksPerHour;

    [Fact]
    public void Pigeon_LivesOnBothMonitorsAndFliesBetweenThem()
    {
        var desktop = new FakeDesktop { Topology = FakeDesktop.TwoMonitors(externalScale: 1.25) };
        var host = new TwoMonitorHost(desktop, seed: 21);

        host.Run(6 * TicksPerHour);

        Assert.Contains(host.Monitors, m => m == FakeDesktop.Laptop);
        Assert.Contains(host.Monitors, m => m == FakeDesktop.External);
        Assert.Contains(host.Landings, r => r.To == FakeDesktop.External);
        Assert.Contains(host.Landings, r => r.To == FakeDesktop.Laptop);
        Assert.Contains(host.Simulation.Journal, e => e.Event is ActionFinished { Intent: IntentKind.Relocate, Outcome: ActionOutcome.Completed });
        Assert.Contains(host.Simulation.Journal, e => e.Event is ActionFinished { Intent: IntentKind.Explore, Outcome: ActionOutcome.Completed });
        Assert.Contains(Gait.Walk, host.Gaits);
    }

    [Fact]
    public void Pigeon_RemembersBothMonitors_AndTheStoryOfTheFirstFlight()
    {
        var desktop = new FakeDesktop { Topology = FakeDesktop.TwoMonitors(externalScale: 1.25) };
        var host = new TwoMonitorHost(desktop, seed: 21);

        host.Run(6 * TicksPerHour);

        var story = host.Simulation.LifeStory;
        var flight = Assert.Single(story, e => e.Kind == LifeEventKind.FirstMultiMonitorTransition);
        var firstVisit = story.First(e => e.Kind == LifeEventKind.FirstVisitToMonitor);
        Assert.Equal(flight.Tick, firstVisit.Tick);
        Assert.Contains(firstVisit.Key, new[] { "first-visit:desktop/external", "first-visit:desktop/laptop" });
        Assert.Equal(story.Select(e => e.Key).Distinct(), story.Select(e => e.Key));

        var now = host.Simulation.LifeSeconds;
        var territories = host.Simulation.Pigeon.Memory.Entries.Where(e => e.Territory).ToList();
        Assert.Equal(2, territories.Count);
        Assert.All(territories, t => Assert.True(host.Simulation.Pigeon.Memory.FamiliarityOf(t.Place, now) > 0.0, t.Place.Value));
        Assert.Contains(host.Simulation.Pigeon.Memory.Entries, e => !e.Territory);
    }

    [Theory]
    [InlineData(21UL)]
    [InlineData(5UL)]
    public void TheCuriousFliesOffAtOnce_TheTimidStaysAtHome(ulong seed)
    {
        var curious = new TwoMonitorHost(new FakeDesktop { Topology = FakeDesktop.TwoMonitors() }, seed, Personality.Average with { Curiosity = 100, Boldness = 100 });
        var timid = new TwoMonitorHost(new FakeDesktop { Topology = FakeDesktop.TwoMonitors() }, seed, Personality.Average with { Curiosity = 0, Boldness = 0 });

        curious.Run(3 * TicksPerHour);
        timid.Run(3 * TicksPerHour);

        Assert.True(FirstFlight(curious) < TicksPerHour / 6, $"первый перелёт любопытного: {FirstFlight(curious)}");
        Assert.DoesNotContain(timid.Simulation.LifeStory, e => e.Kind == LifeEventKind.FirstMultiMonitorTransition);
    }

    [Theory]
    [InlineData(21UL)]
    [InlineData(5UL)]
    public void TheTimidSettlesAtHome_AndGetsAFavoriteMonitor(ulong seed)
    {
        var curious = new TwoMonitorHost(new FakeDesktop { Topology = FakeDesktop.TwoMonitors() }, seed, Personality.Average with { Curiosity = 100, Boldness = 100 });
        var timid = new TwoMonitorHost(new FakeDesktop { Topology = FakeDesktop.TwoMonitors() }, seed, Personality.Average with { Curiosity = 0, Boldness = 0 });

        curious.Run(24 * TicksPerHour);
        timid.Run(24 * TicksPerHour);

        Assert.Contains(timid.Simulation.LifeStory, e => e.Kind == LifeEventKind.FirstFavoriteTerritory);
        Assert.DoesNotContain(curious.Simulation.LifeStory, e => e.Kind == LifeEventKind.FirstFavoriteTerritory);
        Assert.True(curious.Landings.Count > timid.Landings.Count, $"перелёты: любопытный {curious.Landings.Count}, робкий {timid.Landings.Count}");
    }

    [Fact]
    public void UnpluggedMonitor_StartlesThePigeonAndDropsItOntoTheOtherOne()
    {
        var desktop = new FakeDesktop { Topology = FakeDesktop.TwoMonitors() };
        var host = new TwoMonitorHost(desktop, seed: 21);
        host.Run(TicksPerHour / 4);
        var arousal = host.Simulation.Pigeon.Mood.Arousal;
        var unplugged = host.World.PigeonMonitor!.Value;
        var remaining = unplugged == FakeDesktop.Laptop ? FakeDesktop.External : FakeDesktop.Laptop;

        desktop.Topology = remaining == FakeDesktop.Laptop
            ? FakeDesktop.LaptopOnly()
            : new DesktopTopology([FakeDesktop.ExternalScreen() with { IsPrimary = true }], [], TaskbarsKnown: true);
        host.Run(TwoMonitorHost.RefreshEveryTicks + 1);

        var lost = Assert.Single(host.Simulation.Journal, e => e.Event is FootingLost);
        Assert.Equal(new FootingLost(DisplacementReason.TerritoryGone), lost.Event);
        Assert.True(host.Simulation.Pigeon.Mood.Arousal > arousal + 0.1);
        Assert.Equal(remaining, host.World.PigeonMonitor);
        Assert.Contains(Gait.Fly, host.Gaits.TakeLast(TwoMonitorHost.RefreshEveryTicks * TwoMonitorHost.FramesPerTick));

        host.Run(100);
        Assert.Equal(remaining, host.Locomotion.Body.Monitor);
        Assert.False(host.Locomotion.Body.IsAirborne);
    }

    /// <summary>Тик первого перелёта на другой монитор — по хронике.</summary>
    private static long FirstFlight(TwoMonitorHost host) =>
        Assert.Single(host.Simulation.LifeStory, e => e.Kind == LifeEventKind.FirstMultiMonitorTransition).Tick;
}
