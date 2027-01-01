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
    public void MissingOwnerDoesNotStopTheSearch()
    {
        var owners = new[] { -1, 0, 42, 43 };
        Assert.Equal(42, owners.Select(QuartzLayout.ValidPid).First(pid => pid != 0));
    }
}
