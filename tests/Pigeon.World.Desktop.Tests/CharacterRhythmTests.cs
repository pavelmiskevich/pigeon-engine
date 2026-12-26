namespace Pigeon.World.Desktop.Tests;

/// <summary>
/// Суточный ритм голубя трёх характеров на двух мониторах (#93): скука колеблется по характеру,
/// перелёты — склонность, а не порог.
/// </summary>
/// <remarks>
/// Симуляция детерминирована, но ритм одного сида случаен: у робкого одна-три вылазки в сутки, и
/// разные сиды дают от 0 до 11 перелётов. Поэтому цели ритма проверяются медианой по восьми
/// сидам, а не каждым сидом. Числа <c>behavior.json</c> подбирались по этим же сидам: тест —
/// защита от регресса, а не независимое подтверждение; проверка на новых сидах — в ADR-0016.
/// </remarks>
public sealed class CharacterRhythmTests(RhythmFixture fixture) : IClassFixture<RhythmFixture>
{
    private const long TicksPerHour = TwoMonitorHost.TicksPerHour;

    [Fact]
    public void Flights_FollowTheCharacter()
    {
        Assert.InRange(MedianFlights(Character.Average), 20, 30);
        Assert.InRange(MedianFlights(Character.Curious), 40, 60);
        Assert.InRange(MedianFlights(Character.Timid), 2, 6);
    }

    [Fact]
    public void TheTimid_FliesRarelyButNotNever()
    {
        // Робкий изредка улетает: за сутки у большинства сидов есть хоть одна вылазка.
        var timid = Of(Character.Timid);

        Assert.True(timid.Count(r => r.Flights > 0) >= 6, $"с перелётами: {timid.Count(r => r.Flights > 0)} из {timid.Count}");
        Assert.All(timid, r => Assert.True(r.Flights < Of(Character.Curious).Min(c => c.Flights)));
    }

    [Fact]
    public void EveryCharacterFliesMoreThanTheMoreTimidOne()
    {
        Assert.True(MedianFlights(Character.Timid) < MedianFlights(Character.Average));
        Assert.True(MedianFlights(Character.Average) < MedianFlights(Character.Curious));
        Assert.All(RhythmFixture.Seeds, s => Assert.True(fixture.Get(Character.Average, s).Flights < fixture.Get(Character.Curious, s).Flights));
    }

    [Fact]
    public void Boredom_StaysBelowTheLimit_AndDiffersByCharacter()
    {
        var average = MedianBoredom(Character.Average);
        var curious = MedianBoredom(Character.Curious);
        var timid = MedianBoredom(Character.Timid);

        Assert.All(Of(Character.Average), r => Assert.True(r.MeanBoredom < 0.75, $"{r.Seed}: {r.MeanBoredom:F3}"));
        // Скука любопытного заметно ниже предела на всех сидах, калибровочных и независимых
        // (ревью #93, решение владельца 2026-12-26): снятие (×4,7) обязано успевать за ростом (×5,6),
        // иначе скука стоит прижатой к 0,95.
        Assert.All(fixture.Runs.Where(r => r.Character == Character.Curious),
            r => Assert.True(r.MeanBoredom < 0.85, $"сид {r.Seed}: {r.MeanBoredom:F3}"));
        Assert.True(curious > average + 0.2, $"любопытный {curious:F3}, средний {average:F3}");
        Assert.True(timid < average, $"робкий {timid:F3}, средний {average:F3}");
    }

    [Fact]
    public void TheTimid_KeepsAFavoriteMonitor()
    {
        var timid = Of(Character.Timid);

        Assert.True(timid.Count(r => r.HasFavorite) >= 7, $"с любимым: {timid.Count(r => r.HasFavorite)} из {timid.Count}");
    }

    [Fact]
    public void TheCurious_DoesNotSettleOnAMonitor()
    {
        // Спека #93: робот-домосед обживается, любопытного скука гоняет по обоим мониторам,
        // и ни один не становится любимым. Снята была зря — возвращена с перенастройкой
        // баланса (ревью; решение владельца 2026-12-26).
        Assert.DoesNotContain(fixture.Runs, r => r.Character == Character.Curious && r.HasFavorite);
    }

    [Fact]
    public void Rhythm_HoldsOnIndependentSeeds()
    {
        // Числа behavior.json подобраны на RhythmFixture.Seeds; эти сиды — защита от подгонки
        // (#93, ревью; ADR-0016). Те же свойства ритма, но без поправки на калибровку.
        var independent = RhythmFixture.IndependentSeeds;

        Assert.InRange(MedianFlights(Character.Average, independent), 20, 30);
        Assert.InRange(MedianFlights(Character.Curious, independent), 40, 60);
        Assert.InRange(MedianFlights(Character.Timid, independent), 2, 6);
        Assert.All(independent, s => Assert.True(
            fixture.Get(Character.Average, s).Flights < fixture.Get(Character.Curious, s).Flights,
            $"сид {s}: средний летает не реже любопытного"));
        Assert.True(MedianBoredom(Character.Curious, independent) > MedianBoredom(Character.Average, independent) + 0.2);
        Assert.True(MedianBoredom(Character.Timid, independent) < MedianBoredom(Character.Average, independent));
        Assert.All(Of(Character.Average, independent), r => Assert.True(r.MeanBoredom < 0.75, $"сид {r.Seed}: {r.MeanBoredom:F3}"));
        Assert.True(Of(Character.Timid, independent).Count(r => r.HasFavorite) >= 3, "робкий без любимого монитора");
    }

    [Fact]
    public void TheTimid_SettlesBeforeFlying_TheCuriousFliesAtOnce()
    {
        var timid = Of(Character.Timid);
        var curious = Of(Character.Curious);

        Assert.True(timid.Count(r => r.FirstFlightTick is null || r.FirstFlightTick >= TicksPerHour) >= 7);
        Assert.True(Median(curious.Select(r => (double)r.FirstFlightTick!.Value)) < TicksPerHour / 6);
    }

    [Fact]
    public void NoAntiGoals()
    {
        Assert.All(fixture.Runs, r =>
        {
            Assert.Equal(0, r.Flees);
            Assert.True(r.MinFatigueAtSleep >= 0.4, $"{r.Character}/{r.Seed}: заснул при усталости {r.MinFatigueAtSleep:F2}");
            Assert.True(r.LongestSameIntentTicks <= TicksPerHour, $"{r.Character}/{r.Seed}: {r.LongestSameIntent} подряд {r.LongestSameIntentTicks} тиков");
        });
    }

    private List<RhythmRun> Of(Character character, ulong[]? seeds = null) =>
        [.. fixture.Runs.Where(r => r.Character == character && (seeds ?? RhythmFixture.Seeds).Contains(r.Seed))];

    private double MedianFlights(Character character, ulong[]? seeds = null) => Median(Of(character, seeds).Select(r => (double)r.Flights));

    private double MedianBoredom(Character character, ulong[]? seeds = null) => Median(Of(character, seeds).Select(r => r.MeanBoredom));

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        return sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[(sorted.Count / 2) - 1] + sorted[sorted.Count / 2]) / 2.0;
    }
}
