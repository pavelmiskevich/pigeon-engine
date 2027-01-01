using System.Runtime.InteropServices;
using Pigeon.Desktop.Rendering;
using Pigeon.Desktop.Windows;
using Pigeon.Desktop.Windows.Overlay;
using SkiaSharp;

namespace Pigeon.Desktop.Tests;

/// <summary>Проверка отказов UpdateLayeredWindow и Per-Monitor DPI (#64).</summary>
public sealed class OverlayResilienceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "pigeon-overlay-" + Guid.NewGuid().ToString("N"));
    private readonly HostLog _log;

    public OverlayResilienceTests() => _log = new HostLog(_directory);

    public void Dispose()
    {
        _log.Dispose();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void PresentFailureTracker_LogsFailures_HidesAfterThreshold_RateLimitsAndRecovers()
    {
        var tracker = new PresentFailureTracker(_log, hideAfter: 3);

        Assert.False(tracker.OnFailure(5));
        Assert.False(tracker.IsHidden);
        Assert.False(tracker.OnFailure(5));
        Assert.False(tracker.IsHidden);
        Assert.True(tracker.OnFailure(5));
        Assert.True(tracker.IsHidden);

        for (var i = 4; i <= 7; i++)
        {
            Assert.True(tracker.OnFailure(5));
            Assert.Equal(i, tracker.Consecutive);
        }

        tracker.OnSuccess();
        Assert.Equal(0, tracker.Consecutive);
        Assert.False(tracker.IsHidden);

        var logged = Logged();
        Assert.Contains("UpdateLayeredWindow отказал (код Win32 5).", logged, StringComparison.Ordinal);
        Assert.Contains("подряд: 2", logged, StringComparison.Ordinal);
        Assert.Contains("подряд: 4", logged, StringComparison.Ordinal);
        Assert.DoesNotContain("подряд: 3", logged, StringComparison.Ordinal);
        Assert.DoesNotContain("подряд: 5", logged, StringComparison.Ordinal);
        Assert.DoesNotContain("подряд: 6", logged, StringComparison.Ordinal);
        Assert.DoesNotContain("подряд: 7", logged, StringComparison.Ordinal);
        Assert.Equal(1, CountOf(logged, "Оверлей скрыт после 3 отказов"));
        Assert.Contains("Отрисовка оверлея восстановлена после 7 отказов", logged, StringComparison.Ordinal);
    }

    [Fact]
    public void DpiAwarenessCheck_ThrowsExplicitErrorWhenNotPerMonitorV2_AndAllowsAlreadyActiveV2()
    {
        DpiAwarenessCheck.EnsurePerMonitorV2(setSucceeded: true, alreadyPerMonitorV2: false, win32Error: 0, currentAwareness: 2);
        DpiAwarenessCheck.EnsurePerMonitorV2(setSucceeded: false, alreadyPerMonitorV2: true, win32Error: 5, currentAwareness: 2);

        var sysError = Assert.Throws<InvalidOperationException>(() =>
            DpiAwarenessCheck.EnsurePerMonitorV2(setSucceeded: false, alreadyPerMonitorV2: false, win32Error: 5, currentAwareness: 1));
        Assert.Contains("SystemAware", sysError.Message, StringComparison.Ordinal);
        Assert.Contains("5", sysError.Message, StringComparison.Ordinal);

        var unawareError = Assert.Throws<InvalidOperationException>(() =>
            DpiAwarenessCheck.EnsurePerMonitorV2(setSucceeded: false, alreadyPerMonitorV2: false, win32Error: 87, currentAwareness: 0));
        Assert.Contains("Unaware", unawareError.Message, StringComparison.Ordinal);
        Assert.Contains("87", unawareError.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LayoutAt175Percent_OffsetsSpriteAnchor(bool facingLeft)
    {
        var metrics = new PigeonMetrics(
            new SKSize(128, 128),
            new SKPoint(60, 112),
            Stride: 40,
            new ShadowSpec(64, 112, 24, 0.4f, 0.35f));

        const double k = 0.5 * 1.75; // 175% DPI
        const int perchX = 1234;
        const int perchY = 1800;

        var layout = PigeonPainter.PigeonLayout(metrics, k, facingLeft);
        var windowX = perchX + layout.Origin.X;
        var windowY = perchY + layout.Origin.Y;
        var anchorX = facingLeft ? metrics.Frame.Width - metrics.Anchor.X : metrics.Anchor.X;

        Assert.Equal(perchX, windowX + (int)Math.Round(anchorX * k));
        Assert.Equal(perchY, windowY + (int)Math.Round(metrics.Anchor.Y * k));
    }

    [Fact]
    public void Present_AlignsPhysicalAnchorOnEachConnectedMonitor()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var previous = Native.SetThreadDpiAwarenessContext(Native.DpiAwarenessContextPerMonitorAwareV2);
        Assert.NotEqual(IntPtr.Zero, previous);
        try
        {
            var monitors = new WindowsDesktopEnvironment().ReadTopology().Monitors;
            Assert.NotEmpty(monitors);
            var metrics = new PigeonMetrics(
                new SKSize(128, 128), new SKPoint(60, 112), Stride: 40, new ShadowSpec(64, 112, 24, 0.4f, 0.35f));
            using var window = new OverlayWindow("PigeonTestPhysicalAnchor", clickThrough: true);
            foreach (var monitor in monitors)
            {
                var perchX = monitor.Bounds.X + (monitor.Bounds.Width / 2);
                var perchY = monitor.Bounds.Y + (monitor.Bounds.Height / 2);
                var scale = 0.5 * monitor.Scale;
                foreach (var facingLeft in new[] { false, true })
                {
                    var layout = PigeonPainter.PigeonLayout(metrics, scale, facingLeft);
                    window.EnsureSize(layout.Size.Width, layout.Size.Height);
                    // Полностью прозрачный буфер без захвата фокуса и мыши.
                    var clear = new byte[window.Width * window.Height * 4];
                    Marshal.Copy(clear, 0, window.Bits, clear.Length);
                    Assert.True(window.Present(perchX + layout.Origin.X, perchY + layout.Origin.Y),
                        $"UpdateLayeredWindow отказал, код {window.LastPresentError}.");
                    Assert.True(Native.GetWindowRect(window.Handle, out var rect));
                    Assert.Equal((uint)Math.Round(monitor.Scale * 96), Native.GetDpiForWindow(window.Handle));
                    Assert.Equal(layout.Size.Width, rect.Right - rect.Left);
                    Assert.Equal(layout.Size.Height, rect.Bottom - rect.Top);
                    var anchorX = facingLeft ? metrics.Frame.Width - metrics.Anchor.X : metrics.Anchor.X;
                    Assert.Equal(perchX, rect.Left + (int)Math.Round(anchorX * scale));
                    Assert.Equal(perchY, rect.Top + (int)Math.Round(metrics.Anchor.Y * scale));
                }
            }
        }
        finally
        {
            Native.SetThreadDpiAwarenessContext(previous);
        }
    }

    [Fact]
    public void OverlayWindow_PresentWithoutBuffer_ReturnsFalseAndStaysHidden()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var window = new OverlayWindow("PigeonTestUlw64", clickThrough: true);
        Assert.False(window.Present(0, 0));
        Assert.False(window.IsShown);
        Assert.Equal(0, window.LastPresentError);
    }

    [Fact]
    public void MessageLoop_EnablePerMonitorDpi_IsIdempotentOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            MessageLoop.EnablePerMonitorDpi();
        }
        catch (InvalidOperationException)
        {
            // Тестовый хост мог заранее зафиксировать режим DPI процесса — сам отказ проверяется в DpiAwarenessCheck.
            return;
        }

        MessageLoop.EnablePerMonitorDpi();
    }

    private string Logged() => string.Concat(_log.ListFiles().Select(HostLogTests.ReadShared));

    private static int CountOf(string text, string fragment)
    {
        var count = 0;
        for (var at = text.IndexOf(fragment, StringComparison.Ordinal); at >= 0; at = text.IndexOf(fragment, at + fragment.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}
