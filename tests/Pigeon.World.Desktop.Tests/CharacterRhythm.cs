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
    IReadOnlyDictionary<IntentKind, int> Starts);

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
        IntentKind? previous = null;
        long previousStart = -1;
        long run = 0;
        long longest = 0;
        var longestIntent = IntentKind.Wander;

        host.AfterTick = h =>
        {
            var pigeon = h.Simulation.Pigeon;
            boredom += pigeon.Needs.Boredom;

            if (pigeon.IntentStartedTick != previousStart || pigeon.Intent != previous)
            {
                starts[pigeon.Intent] = starts.GetValueOrDefault(pigeon.Intent) + 1;
                if (pigeon.Intent != previous)
                {
                    if (pigeon.Intent == IntentKind.Flee)
                    {
                        flees++;
                    }

                    if (pigeon.Intent == IntentKind.Sleep)
                    {
                        minFatigueAtSleep = Math.Min(minFatigueAtSleep, pigeon.Needs.Fatigue);
                    }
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
            starts);
    }

    public static string Report(IEnumerable<RhythmRun> runs)
    {
        var text = new StringBuilder();
        foreach (var r in runs)
        {
            text.Append(CultureInfo.InvariantCulture, $"{r.Character,-8} seed {r.Seed,2}: boredom {r.MeanBoredom:F3}, flights {r.Flights,3}, ");
            text.Append(CultureInfo.InvariantCulture, $"first {(r.FirstFlightTick is { } t ? (t / 36_000.0).ToString("F2", CultureInfo.InvariantCulture) + " h" : "—")}, ");
            text.Append(CultureInfo.InvariantCulture, $"favorite {r.HasFavorite}, flees {r.Flees}, sleep fatigue ≥ {r.MinFatigueAtSleep:F2}, ");
            text.Append(CultureInfo.InvariantCulture, $"longest {r.LongestSameIntent} {r.LongestSameIntentTicks / 600.0:F1} min; starts ");
            text.AppendLine(string.Join(", ", r.Starts.OrderBy(p => p.Key).Select(p => $"{p.Key} {p.Value}")));
        }

        return text.ToString();
    }
}

/// <summary>
/// Шесть суточных прогонов (три характера, сиды 21 и 5) — один раз на класс тестов. Если задана
/// переменная окружения <c>PIGEON_RHYTHM_REPORT</c>, таблица пишется в этот файл.
/// </summary>
public sealed class RhythmFixture
{
    public static readonly ulong[] Seeds = [21, 5];

    public RhythmFixture()
    {
        var cases = (from c in Enum.GetValues<Character>() from s in Seeds select (c, s)).ToList();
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
