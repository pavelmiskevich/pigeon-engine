using Pigeon.Common.Randomness;
using Pigeon.Core;
using Pigeon.Simulation;
using Pigeon.World.Abstractions;
using Pigeon.World.Desktop.Locomotion;
using Pigeon.World.Desktop.Screen;

namespace Pigeon.World.Desktop.Tests;

/// <summary>
/// Связка хоста на фейковом экране: экран перечитывается раз в 2 с, локомоция идёт кадрами по
/// 1/60 с, её отчёты и потеря опоры уходят в симуляцию входами — так же, как в Desktop-хосте.
/// </summary>
internal sealed class TwoMonitorHost
{
    public const long TicksPerHour = 36_000;
    public const int RefreshEveryTicks = 20;
    public const int FramesPerTick = 6;

    private TimeSpan _now;

    public TwoMonitorHost(FakeDesktop desktop, ulong seed, Personality? personality = null)
    {
        World = new DesktopWorld(desktop, FakeDesktop.FullProbe());
        World.Refresh();
        Simulation = new PigeonSimulation(seed, SimulationOptions.Desktop, personality);
        Simulation.AttachWorld(World);
        Locomotion = new DesktopLocomotion(World, new Pcg32(seed, 3));
    }

    public DesktopWorld World { get; }

    public PigeonSimulation Simulation { get; }

    public DesktopLocomotion Locomotion { get; }

    public HashSet<MonitorKey> Monitors { get; } = [];

    public List<PigeonRelocated> Landings { get; } = [];

    public List<Gait> Gaits { get; } = [];

    /// <summary>Вызывается после каждого тика симуляции — для замеров по тикам.</summary>
    public Action<TwoMonitorHost>? AfterTick { get; set; }

    /// <summary>Хранить ли походку каждого кадра (за сутки это 5 млн значений).</summary>
    public bool RecordGaits { get; init; } = true;

    public void Run(long ticks)
    {
        for (long i = 0; i < ticks; i++)
        {
            if (Simulation.Tick % RefreshEveryTicks == 0)
            {
                var changes = World.Refresh();
                foreach (var displaced in changes.OfType<PigeonDisplaced>())
                {
                    Simulation.Submit(new FootingLost(displaced.Reason));
                }

                Report(Locomotion.OnWorldChanged(changes, _now));
            }

            Simulation.RunTicks(1);
            var pigeon = Simulation.Pigeon;
            Locomotion.Execute(pigeon.Intent, pigeon.IntentTarget, pigeon.IntentStartedTick);
            for (var f = 0; f < FramesPerTick; f++)
            {
                _now += SimulationOptions.Desktop.Step / FramesPerTick;
                Report(Locomotion.Update(_now));
                if (RecordGaits)
                {
                    Gaits.Add(Locomotion.Body.Gait);
                }
            }

            if (Locomotion.Body.Monitor is { } monitor && !Locomotion.Body.IsAirborne)
            {
                Monitors.Add(monitor);
            }

            AfterTick?.Invoke(this);
        }
    }

    private void Report(IReadOnlyList<LocomotionEvent> events)
    {
        foreach (var e in events)
        {
            switch (e)
            {
                case ActionReported report:
                    Simulation.Submit(new ActionFinished(report.Intent, report.IntentStartedTick, report.Outcome, report.Failure));
                    break;
                case FootingGone gone:
                    Simulation.Submit(new FootingLost(gone.Reason));
                    break;
                case LandedOnMonitor landed:
                    Landings.Add(landed.Change);
                    break;
            }
        }
    }
}
