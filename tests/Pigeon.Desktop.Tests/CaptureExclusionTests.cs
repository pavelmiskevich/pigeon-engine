using Pigeon.Desktop.Windows;
using Pigeon.Desktop.Windows.Overlay;

namespace Pigeon.Desktop.Tests;

/// <summary>Исключение окон оверлея из захвата экрана (C15, #77).</summary>
public sealed class CaptureExclusionTests
{
    private static readonly Version Windows2004 = new(10, 0, 19041);

    [Theory]
    [InlineData(18363)]
    [InlineData(19040)]
    public void CaptureExclusionPolicy_SkipsExclusionOnOlderWindows(int build)
    {
        var calls = new List<uint>();
        var (excluded, error) = CaptureExclusionPolicy.Apply(
            true, new Version(10, 0, build), value => { calls.Add(value); return true; },
            () => Native.WdaNone, () => 0);

        Assert.False(excluded);
        Assert.Equal(50, error);
        Assert.Equal([Native.WdaNone], calls);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)] // WDA_MONITOR
    [InlineData(null)]
    public void CaptureExclusionPolicy_RequiresConfirmationAndResetsOnFailure(uint? observed)
    {
        var calls = new List<uint>();
        var (excluded, error) = CaptureExclusionPolicy.Apply(
            true, Windows2004, value => { calls.Add(value); return true; },
            () => calls.Count == 1 ? observed : Native.WdaNone, () => 5);

        Assert.False(excluded);
        Assert.Equal(observed is null ? 5 : 50, error);
        Assert.Equal([Native.WdaExcludeFromCapture, Native.WdaNone], calls);
    }

    [Fact]
    public void CaptureExclusionPolicy_DoesNotReportSuccess_WhenWin32FailsWithoutErrorCode()
    {
        var (excluded, error) = CaptureExclusionPolicy.Apply(
            true, Windows2004, _ => false, () => null, () => 0);
        Assert.False(excluded);
        Assert.Equal(31, error);
    }

    [Fact]
    public void CaptureExclusionPolicy_ReportsFailedReset()
    {
        var (excluded, error) = CaptureExclusionPolicy.Apply(
            true, Windows2004, value => value != Native.WdaNone, () => 1u, () => 5);
        Assert.False(excluded);
        Assert.Equal(5, error);
    }

    [Fact]
    public void CaptureExclusionPolicy_DoesNotReportSuccessfulDisableWhenStillExcluded()
    {
        var (excluded, error) = CaptureExclusionPolicy.Apply(
            false, Windows2004, _ => true, () => Native.WdaExcludeFromCapture, () => 0);
        Assert.True(excluded);
        Assert.NotEqual(0, error);
    }

    [Fact]
    public void CaptureExclusionPolicy_AppliesExcludeFromCapture_WhenSupported()
    {
        var calls = new List<uint>();

        var (excluded, error) = CaptureExclusionPolicy.Apply(
            exclude: true,
            Windows2004,
            affinity =>
            {
                calls.Add(affinity);
                return true;
            },
            () => Native.WdaExcludeFromCapture,
            () => 99);

        Assert.True(excluded);
        Assert.Equal(0, error);
        Assert.Equal([Native.WdaExcludeFromCapture], calls);
    }

    [Fact]
    public void CaptureExclusionPolicy_FallsBackToWdaNone_WhenExcludeFails()
    {
        var calls = new List<uint>();

        var (excluded, error) = CaptureExclusionPolicy.Apply(
            exclude: true,
            Windows2004,
            affinity =>
            {
                calls.Add(affinity);
                return affinity == Native.WdaNone;
            },
            () => Native.WdaNone,
            () => 8);

        Assert.False(excluded);
        Assert.Equal(8, error);
        Assert.Equal([Native.WdaExcludeFromCapture, Native.WdaNone], calls);
    }

    [Fact]
    public void CaptureExclusionPolicy_AppliesWdaNone_WhenCaptureAllowed()
    {
        var calls = new List<uint>();

        var (excluded, error) = CaptureExclusionPolicy.Apply(
            exclude: false,
            Windows2004,
            affinity =>
            {
                calls.Add(affinity);
                return true;
            },
            () => Native.WdaNone,
            () => 99);

        Assert.False(excluded);
        Assert.Equal(0, error);
        Assert.Equal([Native.WdaNone], calls);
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
