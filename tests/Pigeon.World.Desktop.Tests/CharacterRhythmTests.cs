namespace Pigeon.World.Desktop.Tests;

/// <summary>
/// Суточный ритм голубя трёх характеров на двух мониторах (#93): скука, перелёты, любимый монитор.
/// </summary>
public sealed class CharacterRhythmTests(RhythmFixture fixture) : IClassFixture<RhythmFixture>
{
    [Fact]
    public void Fixture_MeasuresAllCharactersOnBothSeeds()
    {
        Assert.Equal(6, fixture.Runs.Count);
        Assert.All(fixture.Runs, r => Assert.InRange(r.MeanBoredom, 0.0, 1.0));
        Assert.All(RhythmFixture.Seeds, s => Assert.True(fixture.Get(Character.Curious, s).Flights > 0));
    }
}
