using System.Runtime.InteropServices;
using Pigeon.Desktop.Windows;
using Pigeon.Desktop.Windows.Overlay;

namespace Pigeon.Desktop.Windows.Tests;

public sealed class OverlayWindowTests
{
    private const uint UlwAlpha = 2;
    private const byte AcSrcAlpha = 1;

    [Fact]
    public void CreateAndPresent_SetsRequiredExtendedStylesAndShowsWindow()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Win32-тесты выполняются только на Windows.");
            return;
        }

        var className = "PigeonTestOverlay_" + Guid.NewGuid().ToString("N");
        using var window = new OverlayWindow(className, clickThrough: false);
        Assert.NotEqual(IntPtr.Zero, window.Handle);

        window.EnsureSize(1, 1);
        Assert.Equal(1, window.Width);
        Assert.Equal(1, window.Height);
        Assert.NotEqual(IntPtr.Zero, window.Bits);

        // Один полупрозрачный BGRA-пиксель (premultiplied alpha).
        Marshal.WriteInt32(window.Bits, unchecked((int)0x80404040));
        window.Present(0, 0);

        Assert.True(window.IsShown);
        Assert.True(Native.IsWindowVisible(window.Handle));

        var exStyle = (uint)Native.GetWindowLongPtrW(window.Handle, Native.GwlExStyle).ToInt64();
        const uint required = Native.WsExLayered | Native.WsExTopmost | Native.WsExToolWindow | Native.WsExNoActivate;
        Assert.Equal(required, exStyle & required);
        Assert.Equal(0u, exStyle & Native.WsExTransparent);

        Assert.True(VerifyDirectUpdateLayeredWindow(window.Handle));

        window.Hide();
        Assert.False(window.IsShown);
        Assert.False(Native.IsWindowVisible(window.Handle));

        window.Dispose();
        window.Dispose();
    }

    [Fact]
    public void ClickThroughOverlay_SetsTransparentExtendedStyle()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Win32-тесты выполняются только на Windows.");
            return;
        }

        var className = "PigeonTestShadow_" + Guid.NewGuid().ToString("N");
        using var window = new OverlayWindow(className, clickThrough: true);

        var exStyle = (uint)Native.GetWindowLongPtrW(window.Handle, Native.GwlExStyle).ToInt64();
        const uint required = Native.WsExLayered | Native.WsExTopmost | Native.WsExToolWindow | Native.WsExNoActivate | Native.WsExTransparent;
        Assert.Equal(required, exStyle & required);
    }

    [Fact]
    public void SameClassName_ReusesRegistrationAndTopmostKeeperRaises()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Win32-тесты выполняются только на Windows.");
            return;
        }

        var className = "PigeonTestShared_" + Guid.NewGuid().ToString("N");
        using var first = new OverlayWindow(className, clickThrough: true);
        using var second = new OverlayWindow(className, clickThrough: false, handCursor: true);
        using var keeper = new TopmostKeeper(first.Handle, second.Handle);

        keeper.Raise();

        Assert.NotEqual(first.Handle, second.Handle);
        Assert.True(keeper.Raises >= 1);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool VerifyDirectUpdateLayeredWindow(IntPtr handle)
    {
        var memoryDc = Native.CreateCompatibleDC(IntPtr.Zero);
        Assert.NotEqual(IntPtr.Zero, memoryDc);
        var bitmap = IntPtr.Zero;
        try
        {
            var header = new Native.BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<Native.BitmapInfoHeader>(),
                Width = 1,
                Height = -1,
                Planes = 1,
                BitCount = 32,
            };
            bitmap = Native.CreateDIBSection(memoryDc, ref header, 0, out var bits, IntPtr.Zero, 0);
            Assert.NotEqual(IntPtr.Zero, bitmap);
            Marshal.WriteInt32(bits, unchecked((int)0x80202020));

            Native.SelectObject(memoryDc, bitmap);
            var destination = new Native.Point { X = 0, Y = 0 };
            var size = new Native.Size { Width = 1, Height = 1 };
            var source = new Native.Point();
            var blend = new Native.BlendFunction { SourceConstantAlpha = 255, AlphaFormat = AcSrcAlpha };
            return Native.UpdateLayeredWindow(handle, IntPtr.Zero, ref destination, ref size, memoryDc, ref source, 0, ref blend, UlwAlpha);
        }
        finally
        {
            if (bitmap != IntPtr.Zero)
            {
                Native.DeleteObject(bitmap);
            }

            Native.DeleteDC(memoryDc);
        }
    }
}
