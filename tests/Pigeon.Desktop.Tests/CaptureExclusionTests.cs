using Pigeon.Desktop.Windows;
using Pigeon.Desktop.Windows.Overlay;

namespace Pigeon.Desktop.Tests;

/// <summary>Исключение окон оверлея из захвата экрана (C15, #77).</summary>
public sealed class CaptureExclusionTests
{
    [Fact]
    public void CaptureExclusionPolicy_AppliesExcludeFromCapture_WhenSupported()
    {
        var calls = new List<uint>();

        var (excluded, error) = CaptureExclusionPolicy.Apply(
            exclude: true,
            affinity =>
            {
                calls.Add(affinity);
                return true;
            },
            () => 99);

        Assert.True(excluded);
        Assert.Equal(0, error);
        Assert.Equal([CaptureExclusionPolicy.WdaExcludeFromCapture], calls);
    }

    [Fact]
    public void CaptureExclusionPolicy_FallsBackToWdaNone_WhenExcludeFails()
    {
        var calls = new List<uint>();

        var (excluded, error) = CaptureExclusionPolicy.Apply(
            exclude: true,
            affinity =>
            {
                calls.Add(affinity);
                return affinity == CaptureExclusionPolicy.WdaNone;
            },
            () => 8);

        Assert.False(excluded);
        Assert.Equal(8, error);
        Assert.Equal([CaptureExclusionPolicy.WdaExcludeFromCapture, CaptureExclusionPolicy.WdaNone], calls);
    }

    [Fact]
    public void CaptureExclusionPolicy_AppliesWdaNone_WhenCaptureAllowed()
    {
        var calls = new List<uint>();

        var (excluded, error) = CaptureExclusionPolicy.Apply(
            exclude: false,
            affinity =>
            {
                calls.Add(affinity);
                return true;
            },
            () => 99);

        Assert.False(excluded);
        Assert.Equal(0, error);
        Assert.Equal([CaptureExclusionPolicy.WdaNone], calls);
    }

    [Fact]
    public void OverlayWindow_DefaultExcludesFromCapture_AndCanToggleOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var window = new OverlayWindow("PigeonTestC15Default", clickThrough: true);
        if (window.IsExcludedFromCapture)
        {
            Assert.Equal(Native.WdaExcludeFromCapture, window.GetDisplayAffinity());
            Assert.Equal(0, window.LastCaptureExclusionError);

            Assert.True(window.SetCaptureExclusion(false));
            Assert.False(window.IsExcludedFromCapture);
            Assert.Equal(Native.WdaNone, window.GetDisplayAffinity());

            Assert.True(window.SetCaptureExclusion(true));
            Assert.True(window.IsExcludedFromCapture);
            Assert.Equal(Native.WdaExcludeFromCapture, window.GetDisplayAffinity());
        }
        else
        {
            Assert.NotEqual(0, window.LastCaptureExclusionError);
            Assert.Equal(Native.WdaNone, window.GetDisplayAffinity());
        }
    }

    [Fact]
    public void OverlayWindow_WithExcludeFromCaptureFalse_UsesWdaNoneOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var window = new OverlayWindow("PigeonTestC15Visible", clickThrough: true, excludeFromCapture: false);
        Assert.False(window.IsExcludedFromCapture);
        Assert.Equal(Native.WdaNone, window.GetDisplayAffinity());
    }
}
