using Pigeon.Common.Randomness;
using Pigeon.Core;
using Pigeon.World.Abstractions;

namespace Pigeon.Simulation.Tests;

/// <summary>Снимок и восстановление симуляции (ADR-0017).</summary>
public sealed class SnapshotTests
{
    private const ulong Seed = 0x5EED_0002UL;
    private static readonly SimulationOptions Options = SimulationOptions.Desktop;

    [Theory]
    [InlineData(0, 5_000)]
    [InlineData(1, 1)]
    [InlineData(1_234, 4_321)]
    [InlineData(9_999, 1)]
    public void RestoredSimulation_ContinuesExactlyLikeTheOriginal(int ticksBefore, int ticksAfter)
    {
        var continuous = Run(ticksBefore + ticksAfter);

        var original = Run(ticksBefore);
        var restored = PigeonSimulation.Restore(original.CreateSnapshot());
        Assert.Equal(original.ComputeStateHash(), restored.ComputeStateHash());

        RunWithPokes(restored, ticksAfter);

        Assert.Equal(continuous.Tick, restored.Tick);
        Assert.Equal(continuous.JournalLength, restored.JournalLength);
        Assert.Equal(continuous.ComputeStateHash(), restored.ComputeStateHash());
    }

    [Fact]
    public void Snapshot_KeepsPendingInputsAndPartialStep()
    {
        var original = new PigeonSimulation(Seed, Options);
        original.Advance(TimeSpan.FromMilliseconds(1_250));
        original.Submit(new UserPoked());

        var restored = PigeonSimulation.Restore(original.CreateSnapshot());
        original.Advance(TimeSpan.FromMilliseconds(80));
        restored.Advance(TimeSpan.FromMilliseconds(80));

        Assert.Equal(13, restored.Tick);
        Assert.Single(restored.Journal);
        Assert.Equal(original.ComputeStateHash(), restored.ComputeStateHash());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PartialReplay_SubmitProducesAValidSnapshotAndRunsOnTheNextTick(bool fromSnapshot)
    {
        JournalEntry[] journal = [new(10, new UserPoked())];
        var simulation = fromSnapshot
            ? PigeonSimulation.ReplayFrom(new PigeonSimulation(Seed, Options).CreateSnapshot(), journal, 3)
            : PigeonSimulation.Replay(Seed, Options, journal, 3);
        simulation.Submit(new UserPetted());
        var restored = PigeonSimulation.Restore(simulation.CreateSnapshot());
        restored.RunTicks(1);

        Assert.Equal(new JournalEntry(4, new UserPetted()), Assert.Single(restored.Journal));
    }

    [Fact]
    public void RestoredFutureInputs_SubmitKeepsEqualTicksInArrivalOrder()
    {
        var snapshot = new PigeonSimulation(Seed, Options).CreateSnapshot() with
        {
            Pending = [new JournalEntry(1, new UserPoked()), new JournalEntry(10, new UserPetted())],
        };
        var simulation = PigeonSimulation.Restore(snapshot);
        simulation.Submit(new UserPetted());
        simulation.Submit(new UserPoked());
        var restored = PigeonSimulation.Restore(simulation.CreateSnapshot());
        restored.RunTicks(10);

        Assert.Equal(
            [new JournalEntry(1, new UserPoked()), new JournalEntry(1, new UserPetted()),
             new JournalEntry(1, new UserPoked()), new JournalEntry(10, new UserPetted())],
            restored.Journal);
    }

    [Fact]
    public void NewPigeon_HasTheBornEntry()
    {
        var simulation = new PigeonSimulation(1, Options);

        var born = Assert.Single(simulation.Pigeon.LifeStory.Events);
        Assert.Equal(new LifeEvent("born", LifeEventKind.Born, null, 0, 0, LifeStory.CurrentVersion), born);
        Assert.Equal(4, SimulationSnapshot.CurrentFormatVersion);
    }

    [Fact]
    public void Snapshot_KeepsTheLifeStoryAcrossRestore()
    {
        var original = Run(2_000);

        var restored = PigeonSimulation.Restore(original.CreateSnapshot());

        Assert.Equal(original.Pigeon.LifeStory.Events, restored.Pigeon.LifeStory.Events);
    }

    [Fact]
    public void JournalFrom_ReturnsEntriesAfterAGlobalPosition()
    {
        var original = Run(3_000);
        var restored = PigeonSimulation.Restore(original.CreateSnapshot());
        RunWithPokes(restored, 3_000);

        Assert.Equal(original.JournalLength, restored.JournalOffset);
        Assert.Equal(restored.Journal, restored.GetJournalFrom(restored.JournalOffset));
        Assert.Empty(restored.GetJournalFrom(restored.JournalLength));
        Assert.Throws<ArgumentOutOfRangeException>(() => restored.GetJournalFrom(restored.JournalOffset - 1));
    }

    [Fact]
    public void Restore_RejectsUnsupportedFormatAndBrokenState()
    {
        var snapshot = Run(100).CreateSnapshot();

        Assert.Throws<NotSupportedException>(() => PigeonSimulation.Restore(snapshot with { FormatVersion = 99 }));
        Assert.Throws<ArgumentException>(() => PigeonSimulation.Restore(
            snapshot with { Pigeon = snapshot.Pigeon with { Needs = snapshot.Pigeon.Needs with { Fatigue = 1.5 } } }));
        Assert.Throws<ArgumentException>(() => PigeonSimulation.Restore(
            snapshot with { Pigeon = snapshot.Pigeon with { Mood = snapshot.Pigeon.Mood with { Valence = -2.0 } } }));
        Assert.Throws<ArgumentException>(() => PigeonSimulation.Restore(
            snapshot with { Pigeon = snapshot.Pigeon with { Personality = snapshot.Pigeon.Personality with { Energy = 101 } } }));
        Assert.Throws<ArgumentException>(() => PigeonSimulation.Restore(
            snapshot with { Pigeon = snapshot.Pigeon with { Intent = (IntentKind)42 } }));
        Assert.Throws<ArgumentOutOfRangeException>(() => PigeonSimulation.Restore(
            snapshot with { Accumulated = Options.Step }));
        Assert.Throws<ArgumentException>(() => PigeonSimulation.Restore(
            snapshot with { RandomStreams = [.. snapshot.RandomStreams, .. snapshot.RandomStreams] }));
        Assert.Throws<ArgumentException>(() => PigeonSimulation.Restore(
            snapshot with { RandomStreams = [KeyValuePair.Create(PigeonSimulation.DecisionStreamName, new Pcg32State(1, 2))] }));
    }

    [Fact]
    public void Validate_RejectsInvalidAccumulated()
    {
        var snapshot = Run(100).CreateSnapshot();

        Assert.Throws<ArgumentOutOfRangeException>(() => (snapshot with { Accumulated = TimeSpan.FromTicks(-1) }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (snapshot with { Accumulated = Options.Step }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (snapshot with { Accumulated = TimeSpan.FromHours(1) }).Validate());
    }

    [Fact]
    public void Validate_RejectsInvalidPigeonState()
    {
        var snapshot = Run(100).CreateSnapshot();
        var place = new PlaceKey("desktop/main");

        // Needs
        Assert.Throws<ArgumentException>(() => (snapshot with { Pigeon = snapshot.Pigeon with { Needs = new Needs(double.NaN, 0, 0) } }).Validate());
        Assert.Throws<ArgumentException>(() => (snapshot with { Pigeon = snapshot.Pigeon with { Needs = new Needs(-0.1, 0, 0) } }).Validate());
        Assert.Throws<ArgumentException>(() => (snapshot with { Pigeon = snapshot.Pigeon with { Needs = new Needs(0, 1.5, 0) } }).Validate());

        // Mood
        Assert.Throws<ArgumentException>(() => (snapshot with { Pigeon = snapshot.Pigeon with { Mood = new Mood(double.NaN, 0, 0) } }).Validate());
        Assert.Throws<ArgumentException>(() => (snapshot with { Pigeon = snapshot.Pigeon with { Mood = new Mood(0, 1.5, 0) } }).Validate());
        Assert.Throws<ArgumentException>(() => (snapshot with { Pigeon = snapshot.Pigeon with { Mood = new Mood(0, 0, -0.1) } }).Validate());

        // Personality
        Assert.Throws<ArgumentException>(() => (snapshot with { Pigeon = snapshot.Pigeon with { Personality = snapshot.Pigeon.Personality with { Energy = 101 } } }).Validate());
        Assert.Throws<ArgumentException>(() => (snapshot with { Pigeon = snapshot.Pigeon with { Personality = snapshot.Pigeon.Personality with { Curiosity = -1 } } }).Validate());

        // Intent and ticks
        Assert.Throws<ArgumentException>(() => (snapshot with { Pigeon = snapshot.Pigeon with { Intent = (IntentKind)99 } }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (snapshot with { Pigeon = snapshot.Pigeon with { IntentStartedTick = -1 } }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (snapshot with { Pigeon = snapshot.Pigeon with { IntentStartedTick = long.MinValue } }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (snapshot with { Pigeon = snapshot.Pigeon with { IntentStartedTick = snapshot.Tick + 1, IntentEndsTick = snapshot.Tick + 1 } }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (snapshot with { Pigeon = snapshot.Pigeon with { IntentEndsTick = snapshot.Pigeon.IntentStartedTick - 1 } }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (snapshot with { Pigeon = snapshot.Pigeon with { AbsenceSeconds = -1 } }).Validate());

        // Memory
        Assert.Throws<ArgumentException>(() => (snapshot with { Pigeon = snapshot.Pigeon with { Memory = [new PlaceMemoryEntry(place, double.NaN, 0, 1, false)] } }).Validate());
        Assert.Throws<ArgumentException>(() => (snapshot with { Pigeon = snapshot.Pigeon with { Memory = [new PlaceMemoryEntry(place, 0.5, 0, 1, false), new PlaceMemoryEntry(place, 0.6, 1, 2, false)] } }).Validate());

        // LifeStory
        var born = new LifeEvent("born", LifeEventKind.Born, null, 0, 0, LifeStory.CurrentVersion);
        Assert.Throws<ArgumentException>(() => (snapshot with { Pigeon = snapshot.Pigeon with { LifeStory = [born, born] } }).Validate());
        Assert.Throws<ArgumentNullException>(() => (snapshot with { Pigeon = snapshot.Pigeon with { LifeStory = [null!] } }).Validate());
    }

    [Fact]
    public void Validate_RejectsInvalidRandomStreamsCooldownsAndAffordances()
    {
        var snapshot = Run(100).CreateSnapshot();

        // RandomStreams
        Assert.Throws<ArgumentException>(() => (snapshot with { RandomStreams = [KeyValuePair.Create("s", new Pcg32State(1, 2))] }).Validate());
        Assert.Throws<ArgumentException>(() => (snapshot with { RandomStreams = [.. snapshot.RandomStreams, .. snapshot.RandomStreams] }).Validate());
        Assert.Throws<ArgumentException>(() => (snapshot with { RandomStreams = [KeyValuePair.Create(string.Empty, new Pcg32State(1, 1))] }).Validate());
        Assert.Throws<ArgumentNullException>(() => (snapshot with { RandomStreams = [KeyValuePair.Create<string, Pcg32State>(null!, new Pcg32State(1, 1))] }).Validate());

        // Cooldowns
        Assert.Throws<ArgumentException>(() => (snapshot with { Cooldowns = [KeyValuePair.Create((IntentKind)99, 10L)] }).Validate());
        Assert.Throws<ArgumentException>(() => (snapshot with { Cooldowns = [KeyValuePair.Create(IntentKind.Explore, 10L), KeyValuePair.Create(IntentKind.Explore, 20L)] }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (snapshot with { Cooldowns = [KeyValuePair.Create(IntentKind.Explore, -1L)] }).Validate());

        // Affordances
        var a1 = new Affordance(new AffordanceId(1), new PlaceKey("desktop/main"), AffordanceKind.PerchSpot, 0.5, 0.1, TimeSpan.FromSeconds(1));
        Assert.Throws<ArgumentNullException>(() => (snapshot with { Affordances = [null!] }).Validate());
        Assert.Throws<ArgumentException>(() => (snapshot with { Affordances = [a1 with { Attractiveness = double.NaN }] }).Validate());
        Assert.Throws<ArgumentException>(() => (snapshot with { Affordances = [a1, a1] }).Validate());
    }

    [Fact]
    public void Validate_AndRestore_RejectInvalidPendingEntries()
    {
        var snapshot = Run(100).CreateSnapshot();

        var nullEvent = snapshot with { Pending = [new JournalEntry(snapshot.Tick + 1, null!)] };
        Assert.Throws<ArgumentException>(nullEvent.Validate);
        Assert.Throws<ArgumentException>(() => PigeonSimulation.Restore(nullEvent));

        var unsorted = snapshot with
        {
            Pending = [new JournalEntry(snapshot.Tick + 5, new UserPoked()), new JournalEntry(snapshot.Tick + 2, new UserPoked())],
        };
        Assert.Throws<ArgumentException>(unsorted.Validate);
        Assert.Throws<ArgumentException>(() => PigeonSimulation.Restore(unsorted));

        var past = snapshot with { Pending = [new JournalEntry(snapshot.Tick, new UserPoked())] };
        Assert.Throws<ArgumentException>(past.Validate);

        var equalTicks = snapshot with
        {
            Pending = [new JournalEntry(snapshot.Tick + 1, new UserPoked()), new JournalEntry(snapshot.Tick + 1, new UserPetted())],
        };
        equalTicks.Validate();
    }

    [Fact]
    public void Replay_AndReplayFrom_RejectNullEventsAndHandleMaxTickWithoutOverflow()
    {
        var snapshot = Run(100).CreateSnapshot();

        Assert.Throws<ArgumentException>(() => PigeonSimulation.Replay(1, Options, [new JournalEntry(1, null!)], ticks: 1));
        Assert.Throws<ArgumentException>(() => PigeonSimulation.ReplayFrom(snapshot, [new JournalEntry(snapshot.Tick + 1, null!)], snapshot.Tick + 1));

        var maxSnapshot = snapshot with
        {
            Tick = long.MaxValue,
            Pigeon = snapshot.Pigeon with { IntentEndsTick = long.MaxValue },
        };

        Assert.Throws<ArgumentException>(() => PigeonSimulation.ReplayFrom(maxSnapshot, [new JournalEntry(1, new UserPoked())], long.MaxValue));
        Assert.Throws<ArgumentException>(() => PigeonSimulation.ReplayFrom(maxSnapshot, [new JournalEntry(long.MinValue, new UserPoked())], long.MaxValue));

        var replayed = PigeonSimulation.ReplayFrom(maxSnapshot, [], long.MaxValue);
        Assert.Equal(long.MaxValue, replayed.Tick);
    }

    [Fact]
    public void ForgettingTheSavedJournal_KeepsTheStateAndFreesTheEntries()
    {
        // #50: хост забывает подтверждённый хранилищем журнал — память не растёт, жизнь та же.
        var continuous = Run(6_000);
        var trimmed = Run(0);
        var counts = new List<int>();
        for (var save = 0; save < 6; save++)
        {
            RunWithPokes(trimmed, 1_000);
            var snapshot = trimmed.CreateSnapshot();
            trimmed.ForgetJournalBefore(snapshot.JournalLength);
            counts.Add(trimmed.Journal.Count);
        }

        Assert.Equal(continuous.ComputeStateHash(), trimmed.ComputeStateHash());
        Assert.Equal(continuous.JournalLength, trimmed.JournalLength);
        Assert.Equal(trimmed.JournalLength, trimmed.JournalOffset);
        Assert.All(counts, c => Assert.Equal(0, c));
        Assert.Throws<ArgumentOutOfRangeException>(() => trimmed.GetJournalFrom(trimmed.JournalOffset - 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => trimmed.ForgetJournalBefore(trimmed.JournalLength + 1));

        // Забыть меньше, чем уже забыто, — ничего не меняет.
        trimmed.ForgetJournalBefore(0);
        Assert.Equal(trimmed.JournalLength, trimmed.JournalOffset);
    }

    private static PigeonSimulation Run(int ticks)
    {
        var simulation = new PigeonSimulation(Seed, Options);
        RunWithPokes(simulation, ticks);
        return simulation;
    }

    /// <summary>Тычок каждые 777 тиков по глобальному номеру — одинаково при любой нарезке прогона.</summary>
    private static void RunWithPokes(PigeonSimulation simulation, int ticks)
    {
        for (var i = 0; i < ticks; i++)
        {
            if ((simulation.Tick + 1) % 777 == 0)
            {
                simulation.Submit(new UserPoked());
            }

            simulation.RunTicks(1);
        }
    }
}
