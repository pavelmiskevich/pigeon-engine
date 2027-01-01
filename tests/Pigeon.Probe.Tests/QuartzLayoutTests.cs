using Pigeon.Desktop.MacOS;
using Pigeon.World.Desktop.Capabilities;

namespace Pigeon.Probe.Tests;

public sealed class QuartzLayoutTests
{
    [Theory]
    [InlineData(1920, 0, 1920, 0)]
    [InlineData(-1920, 0, -3840, 0)]
    [InlineData(0, -1080, 0, -2160)]
    [InlineData(0, 1080, 0, 1080)]
    [InlineData(1920, -100, 1920, -200)]
    public void RetinaNeighborSharesAnEdgeWithPrimary(int x, int y, int left, int top)
    {
        var displays = QuartzLayout.Arrange([
            new(new PixelRect(x, y, 1920, 1080), 2, false),
            new(new PixelRect(0, 0, 1920, 1080), 1, true),
        ]);
        Assert.Equal(new PixelRect(0, 0, 1920, 1080), displays[0].Bounds);
        Assert.Equal(new PixelRect(left, top, 3840, 2160), displays[1].Bounds);
        Assert.Equal(displays[1].Bounds, displays[1].WorkArea);
    }

    [Fact]
    public void ThreeScreensUseThePreviousPhysicalEdge()
    {
        var monitors = QuartzLayout.Arrange([
            new(new PixelRect(0, 0, 1200, 800), 2, true),
            new(new PixelRect(2400, 0, 1200, 800), 2, false),
            new(new PixelRect(1200, 0, 1200, 800), 1, false),
        ]);
        Assert.Equal([0, 2400, 3600], monitors.Select(m => m.Bounds.X));
    }

    [Fact]
    public void ThreeScreensTwoOverOne_TriesSecondTouchingParentToAvoidOverlap()
    {
        var monitors = QuartzLayout.Arrange([
            new(new PixelRect(0, 0, 1000, 1000), 1, true),
            new(new PixelRect(1000, 0, 1000, 1000), 2, false),
            new(new PixelRect(0, 1000, 2000, 1000), 1, false),
        ]);

        Assert.Equal(3, monitors.Count);
        Assert.Equal(new PixelRect(0, 0, 1000, 1000), monitors[0].Bounds);
        Assert.Equal(new PixelRect(1000, 0, 2000, 2000), monitors[1].Bounds);
        Assert.Equal(new PixelRect(0, 2000, 2000, 1000), monitors[2].Bounds);
    }

    [Fact]
    public void UniformScale_AllowsGapAndCornerTouchingLayouts()
    {
        var gap = QuartzLayout.Arrange([
            new(new PixelRect(0, 0, 1920, 1080), 2, true),
            new(new PixelRect(2120, 0, 1920, 1080), 2, false),
        ]);
        Assert.Equal(2, gap.Count);
        Assert.Equal(new PixelRect(4240, 0, 3840, 2160), gap[1].Bounds);

        var corner = QuartzLayout.Arrange([
            new(new PixelRect(0, 0, 1920, 1080), 1, true),
            new(new PixelRect(1920, 1080, 1920, 1080), 1, false),
        ]);
        Assert.Equal(2, corner.Count);
        Assert.Equal(new PixelRect(1920, 1080, 1920, 1080), corner[1].Bounds);
    }

    [Fact]
    public void InvalidOrAmbiguousLayouts_ReturnEmpty()
    {
        Assert.Empty(QuartzLayout.Arrange([]));
        Assert.Empty(QuartzLayout.Arrange([new(new PixelRect(0, 0, 1920, 1080), 1, false)]));
        Assert.Empty(QuartzLayout.Arrange([
            new(new PixelRect(0, 0, 1920, 1080), 1, true),
            new(new PixelRect(1000, 0, 1920, 1080), 1, false),
        ]));
        Assert.Empty(QuartzLayout.Arrange([
            new(new PixelRect(0, 0, 1920, 1080), 1, true),
            new(new PixelRect(2120, 0, 1920, 1080), 2, false),
        ]));
        Assert.Empty(QuartzLayout.Arrange([new(new PixelRect(0, 0, 1920, 1080), 0, true)]));
        Assert.Empty(QuartzLayout.Arrange([new(new PixelRect(0, 0, 1920, 1080), double.NaN, true)]));
        Assert.Empty(QuartzLayout.Arrange([new(new PixelRect(0, 0, 1920, 1080), double.PositiveInfinity, true)]));
        Assert.Empty(QuartzLayout.Arrange([new(new PixelRect(0, 0, 0, 1080), 1, true)]));
        Assert.Empty(QuartzLayout.Arrange([new(new PixelRect(0, 0, 100, 100), 0.0001, true)]));
        Assert.Empty(QuartzLayout.Arrange([new(new PixelRect(0, 0, int.MaxValue, 100), 2, true)]));
    }

    [Fact]
    public void TryRoundToInt_RoundsNegativeFractionsAndRejectsOverflow()
    {
        Assert.True(QuartzLayout.TryRoundToInt(-1919.6, out var rounded));
        Assert.Equal(-1920, rounded);
        Assert.False(QuartzLayout.TryRoundToInt(double.NaN, out _));
        Assert.False(QuartzLayout.TryRoundToInt(1e20, out _));
    }

    [Fact]
    public void MissingOwnerDoesNotStopTheSearch()
    {
        var owners = new[] { -1, 0, 42, 43 };
        Assert.Equal(42, owners.Select(QuartzLayout.ValidPid).First(pid => pid != 0));
    }
}
