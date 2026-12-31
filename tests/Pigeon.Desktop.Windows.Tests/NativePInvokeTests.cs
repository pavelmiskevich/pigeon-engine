using System.Runtime.InteropServices;
using Pigeon.Desktop.Windows;
using Pigeon.Desktop.Windows.Overlay;
using Pigeon.World.Desktop.Capabilities;

namespace Pigeon.Desktop.Windows.Tests;

public sealed class NativePInvokeTests
{
    private const uint MfString = 0x0000;
    private const uint MfSeparator = 0x0800;

    [Fact]
    public void MonitorEnumerationAndDpi_InvokeCleanly()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Win32-тесты выполняются только на Windows.");
            return;
        }

        var previous = Native.SetThreadDpiAwarenessContext(-4);
        try
        {
            var monitors = 0;
            var ok = Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
            {
                var info = new Native.MonitorInfoEx { Size = Marshal.SizeOf<Native.MonitorInfoEx>() };
                Assert.True(Native.GetMonitorInfoEx(monitor, ref info));

                var dpiHr = Native.GetDpiForMonitor(monitor, Native.MdtEffectiveDpi, out var dpiX, out var dpiY);
                if (dpiHr == 0)
                {
                    Assert.True(dpiX > 0 && dpiY > 0);
                }

                monitors++;
                return true;
            }, IntPtr.Zero);

            Assert.True(ok);
            Assert.True(monitors >= 1);
        }
        finally
        {
            if (previous != IntPtr.Zero)
            {
                Native.SetThreadDpiAwarenessContext(previous);
            }
        }
    }

    [Fact]
    public void CursorPopupMenuDwmAndFullscreen_InvokeCleanly()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Win32-тесты выполняются только на Windows.");
            return;
        }

        _ = CursorPosition.Read();
        _ = Native.GetCursorPos(out _);

        var menu = Native.CreatePopupMenu();
        Assert.NotEqual(IntPtr.Zero, menu);
        try
        {
            Assert.True(Native.AppendMenuW(menu, MfString, (UIntPtr)1, "Пункт"));
            Assert.True(Native.AppendMenuW(menu, MfSeparator, UIntPtr.Zero, null));
        }
        finally
        {
            Assert.True(Native.DestroyMenu(menu));
        }

        var className = "PigeonTestDwm_" + Guid.NewGuid().ToString("N");
        using var window = new OverlayWindow(className, clickThrough: true);
        _ = Native.DwmGetWindowAttribute(window.Handle, Native.DwmwaExtendedFrameBounds, out _, Marshal.SizeOf<Native.Rect>());
        _ = Native.DwmGetWindowAttributeInt(window.Handle, Native.DwmwaCloaked, out _, sizeof(int));

        _ = FullscreenState.Read();
    }

    [Fact]
    public void WindowsCapabilityProbeAndEnvironment_ReturnValidData()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Win32-тесты выполняются только на Windows.");
            return;
        }

        var probe = new WindowsCapabilityProbe().Probe();
        Assert.Equal("Windows", probe.Environment.Os);
        Assert.NotEmpty(probe.Checks);
        Assert.NotEmpty(probe.Monitors);
        Assert.Contains(probe.Checks, c => c.Capability == Capability.TransparentOverlay);
        Assert.Contains(probe.Checks, c => c.Capability == Capability.ClickThrough);
        Assert.Contains(probe.Checks, c => c.Capability == Capability.AlwaysOnTop);
        Assert.Contains(probe.Checks, c => c.Capability == Capability.NoFocusNoTaskbar);

        var topology = new WindowsDesktopEnvironment().ReadTopology();
        Assert.NotEmpty(topology.Monitors);
        Assert.All(topology.Monitors, m =>
        {
            Assert.True(m.Bounds.Width > 0);
            Assert.True(m.Bounds.Height > 0);
            Assert.True(m.Scale > 0);
        });
    }
}
