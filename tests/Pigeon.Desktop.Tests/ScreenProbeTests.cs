using Pigeon.Desktop.Windows;
using Pigeon.World.Desktop.Capabilities;

namespace Pigeon.Desktop.Tests;

public sealed class ScreenProbeTests
{
    [Fact]
    public void ProductProbeOnlyChecksScreenWorldCursorAndQuietMode()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var result = new WindowsCapabilityProbe().ProbeScreenWorld();
        Capability[] expected =
        [
            Capability.TransparentOverlay, Capability.ClickThrough, Capability.AlwaysOnTop,
            Capability.NoFocusNoTaskbar, Capability.MonitorEnumeration, Capability.MonitorEvents,
            Capability.GlobalCursor, Capability.FullscreenDetection,
        ];
        Assert.Equal(expected.Order(), result.Checks.Select(check => check.Capability).Order());
    }
}
