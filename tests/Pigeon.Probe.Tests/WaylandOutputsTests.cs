using Pigeon.Desktop.Linux;
using Pigeon.World.Desktop.Capabilities;

namespace Pigeon.Probe.Tests;

public sealed class WaylandOutputsTests
{
    [Fact]
    public void AdvertisedOutputsWithoutGeometryDoNotUnlockScreenWorld()
    {
        var check = WaylandOutputs.Check(["wl_output", "wl_output", "zxdg_output_manager_v1"]);
        var result = new CapabilityProbeResult(new ProbeEnvironment("Linux", "", "arm64", "wayland", null),
            [
                new(Capability.TransparentOverlay, CapabilityStatus.Available, ""),
                new(Capability.ClickThrough, CapabilityStatus.Available, ""),
                new(Capability.AlwaysOnTop, CapabilityStatus.Available, ""),
                new(Capability.NoFocusNoTaskbar, CapabilityStatus.Available, ""),
                check,
            ], [], 0);
        Assert.Empty(result.Monitors);
        Assert.Equal(CapabilityStatus.Limited, check.Status);
        Assert.False(check.IsUsable);
        Assert.Contains("2", check.Note, StringComparison.Ordinal);
        Assert.Equal(DesktopLevel.WindowMode, result.Level);
        Assert.Equal([Capability.MonitorEnumeration], DesktopLevels.MissingForNextLevel(result.Checks));
        Assert.Equal(CapabilityStatus.Unavailable, WaylandOutputs.Check([]).Status);
    }
}
