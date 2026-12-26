using System.Globalization;
using System.Text;
using Pigeon.Core;

namespace Pigeon.World.Desktop.Tests;

/// <summary>Характеры суточного стенда (#93).</summary>
internal enum Character
{
    Average,
    Curious,
    Timid,
}

/// <summary>
/// Итог суточной жизни одного голубя на двух мониторах.
/// </summary>
/// <param name="MeanBoredom">Средняя скука по всем тикам.</param>
/// <param name="Flights">Посадок на монитор после перелёта.</param>
/// <param name="FirstFlightTick">Тик первого перелёта на другой монитор по хронике; null — не было.</param>
/// <param name="HasFavorite">Есть ли в хронике <see cref="LifeEventKind.FirstFavoriteTerritory"/>.</param>
/// <param name="Flees">Сколько раз голубь переходил в <see cref="IntentKind.Flee"/>.</param>
/// <param name="MinFatigueAtSleep">Наименьшая усталость в тик засыпания; бесконечность — сна не было.</param>
/// <param name="LongestSameIntentTicks">Самая длинная серия тиков подряд с одним и тем же намерением.</param>
/// <param name="LongestSameIntent">Какое намерение дало эту серию.</param>
internal sealed record RhythmRun(
    Character Character,
    ulong Seed,
    double MeanBoredom,
    int Flights,
    long? FirstFlightTick,
    bool HasFavorite,
    int Flees,
    double MinFatigueAtSleep,
    long LongestSameIntentTicks,
    IntentKind LongestSameIntent,
    IReadOnlyDictionary<IntentKind, int> Starts,
    IReadOnlyDictionary<IntentKind, long> Ticks)
{
    public long? FavoriteTick { get; init; }
}

/// <summary>Замер суточного ритма голубя на двух мониторах (#93).</summary>
internal static class CharacterRhythm
{
    public static Personality PersonalityOf(Character character) => character switch
    {
        Character.Curious => Personality.Average with { Curiosity = 100, Boldness = 100 },
        Character.Timid => Personality.Average with { Curiosity = 0, Boldness = 0 },
        _ => Personality.Average,
    };

    public static RhythmRun Measure(Character character, ulong seed, long ticks)
    {
        var host = new TwoMonitorHost(new FakeDesktop { Topology = FakeDesktop.TwoMonitors() }, seed, PersonalityOf(character))
        {
            RecordGaits = false,
        };

        var boredom = 0.0;
        var flees = 0;
        var minFatigueAtSleep = double.PositiveInfinity;
        var starts = new Dictionary<IntentKind, int>();
        var spent = new Dictionary<IntentKind, long>();
        IntentKind? previous = null;
        long previousStart = -1;
        long run = 0;
        long longest = 0;
        var longestIntent = IntentKind.Wander;

        host.AfterTick = h =>
        {
            var pigeon = h.Simulation.Pigeon;
            boredom += pigeon.Needs.Boredom;
            spent[pigeon.Intent] = spent.GetValueOrDefault(pigeon.Intent) + 1;

            if (pigeon.IntentStartedTick != previousStart || pigeon.Intent != previous)
            {
                // Считается каждый новый старт, даже когда то же намерение restarted подряд
                // (два Sleep или Flee одно за другим) (#93, ревью).
                starts[pigeon.Intent] = starts.GetValueOrDefault(pigeon.Intent) + 1;
                if (pigeon.Intent == IntentKind.Flee)
                {
                    flees++;
                }

                if (pigeon.Intent == IntentKind.Sleep)
                {
                    minFatigueAtSleep = Math.Min(minFatigueAtSleep, pigeon.Needs.Fatigue);
                }
            }

            run = pigeon.Intent == previous ? run + 1 : 1;
            if (run > longest)
            {
                longest = run;
                longestIntent = pigeon.Intent;
            }

            previous = pigeon.Intent;
            previousStart = pigeon.IntentStartedTick;
        };

        host.Run(ticks);

        var story = host.Simulation.LifeStory;
        var first = story.FirstOrDefault(e => e.Kind == LifeEventKind.FirstMultiMonitorTransition);
        return new RhythmRun(
            character,
            seed,
            boredom / ticks,
            host.Landings.Count,
            first?.Tick,
            story.Any(e => e.Kind == LifeEventKind.FirstFavoriteTerritory),
            flees,
            minFatigueAtSleep,
            longest,
            longestIntent,
            starts,
            spent)
        {
            FavoriteTick = story.FirstOrDefault(e => e.Kind == LifeEventKind.FirstFavoriteTerritory)?.Tick,
        };
    }

    public static string Report(IEnumerable<RhythmRun> runs)
    {
        var text = new StringBuilder();
        foreach (var r in runs)
        {
            text.Append(CultureInfo.InvariantCulture, $"{r.Character,-8} seed {r.Seed,2}: boredom {r.MeanBoredom:F3}, flights {r.Flights,3}, ");
            text.Append(CultureInfo.InvariantCulture, $"first {(r.FirstFlightTick is { } t ? (t / 36_000.0).ToString("F2", CultureInfo.InvariantCulture) + " h" : "—")}, ");
            text.Append(CultureInfo.InvariantCulture, $"favorite {(r.FavoriteTick is { } f ? (f / 36_000.0).ToString("F2", CultureInfo.InvariantCulture) + " h" : "—")}, flees {r.Flees}, sleep fatigue ≥ {r.MinFatigueAtSleep:F2}, ");
            text.Append(CultureInfo.InvariantCulture, $"longest {r.LongestSameIntent} {r.LongestSameIntentTicks / 600.0:F1} min; starts ");
            text.AppendLine(string.Join(", ", r.Starts.OrderBy(p => p.Key).Select(p => $"{p.Key} {p.Value}")));
            text.Append("    time: ");
            text.AppendLine(string.Join(", ", r.Ticks.OrderBy(p => p.Key).Select(p => string.Create(CultureInfo.InvariantCulture, $"{p.Key} {100.0 * p.Value / r.Ticks.Values.Sum():F1}% ({p.Value / (double)r.Starts.GetValueOrDefault(p.Key, 1) / 10.0:F0} s)"))));
        }

        return text.ToString();
    }
}

/// <summary>
/// 36 суточных прогонов (три характера × восемь калибровочных и четыре независимых сида) — один
/// раз на класс тестов. Если задана переменная окружения <c>PIGEON_RHYTHM_REPORT</c>, таблица
/// пишется в этот файл.
/// </summary>
public sealed class RhythmFixture
{
    /// <summary>Сида, на которых подбирались числа <c>behavior.json</c>.</summary>
    public static readonly ulong[] Seeds = [21, 5, 1, 2, 3, 7, 11, 42];

    /// <summary>
    /// Независимые сиды (#93, ревью; ADR-0016): числа на них не подбирались, они проверяют,
    /// что ритм — склонность, а не подгонка под восемь известных прогонов.
    /// </summary>
    public static readonly ulong[] IndependentSeeds = [13, 17, 29, 41];

    public RhythmFixture()
    {
        ulong[] seeds = [.. Seeds, .. IndependentSeeds];
        var cases = (from c in Enum.GetValues<Character>() from s in seeds select (c, s)).ToList();
        var runs = new RhythmRun[cases.Count];
        Parallel.For(0, cases.Count, i => runs[i] = CharacterRhythm.Measure(cases[i].c, cases[i].s, 24 * TwoMonitorHost.TicksPerHour));
        Runs = runs;

        if (Environment.GetEnvironmentVariable("PIGEON_RHYTHM_REPORT") is { Length: > 0 } path)
        {
            File.WriteAllText(path, CharacterRhythm.Report(Runs));
        }
    }

    internal IReadOnlyList<RhythmRun> Runs { get; }

    internal RhythmRun Get(Character character, ulong seed) => Runs.Single(r => r.Character == character && r.Seed == seed);
}
