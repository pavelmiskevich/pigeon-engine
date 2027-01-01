using System.Runtime.InteropServices;
using Pigeon.Desktop.Windows.Overlay;

namespace Pigeon.Desktop.Tests;

/// <summary>Правила TopmostKeeper и восстановления фокуса PopupMenu (#114).</summary>
public sealed class OverlayPopupTests
{
    private static readonly IntPtr Pigeon = new(0x100);
    private static readonly IntPtr Shadow = new(0x200);
    private static readonly IntPtr External = new(0x300);
    private static readonly IntPtr Other = new(0x400);
    private static readonly IntPtr[] Own = [Shadow, Pigeon];

    [Fact]
    public void TopmostPolicy_IgnoresPopupMenusAndChildWindows()
    {
        Assert.True(TopmostPolicy.ShouldIgnoreWindow(External, External, "#32768"));
        Assert.True(TopmostPolicy.ShouldIgnoreWindow(External, Other, "Toast"));
        Assert.False(TopmostPolicy.ShouldIgnoreWindow(External, External, "Toast"));
    }

    [Fact]
    public void TopmostPolicy_IgnoresOwnThreadAndWindows()
    {
        Assert.True(TopmostPolicy.ShouldIgnoreEvent(false, 0, External, Own, 42, 42));
        Assert.True(TopmostPolicy.ShouldIgnoreEvent(false, 0, Pigeon, Own, 2, 1));
        Assert.False(TopmostPolicy.ShouldIgnoreEvent(false, 0, External, Own, 2, 1));
    }

    [Fact]
    public void TopmostPolicy_IgnoresEventsWhileSuspended()
    {
        Assert.True(TopmostPolicy.ShouldIgnoreEvent(true, 0, External, Own, 2, 1));
    }

    [Fact]
    public void TopmostPolicy_IgnoresChildObjectsAndMissingWindows()
    {
        Assert.True(TopmostPolicy.ShouldIgnoreEvent(false, 1, External, Own, 2, 1));
        Assert.True(TopmostPolicy.ShouldIgnoreEvent(false, 0, IntPtr.Zero, Own, 2, 1));
    }

    [Fact]
    public void PopupMenuFocus_RestoresPreviousWhenOwnerRemainsForeground()
    {
        Assert.True(PopupMenuFocus.ShouldRestore(true, External, Pigeon, Pigeon));
    }

    [Fact]
    public void PopupMenuFocus_DoesNotRestoreAfterSwitchRegardlessOfMenuResult()
    {
        Assert.False(PopupMenuFocus.ShouldRestore(true, External, Pigeon, Other));
        Assert.False(PopupMenuFocus.ShouldRestore(true, External, Pigeon, IntPtr.Zero));
    }

    [Fact]
    public void PopupMenuFocus_DoesNotRestoreWhenActivationFailed()
    {
        Assert.False(PopupMenuFocus.ShouldRestore(false, External, Pigeon, Pigeon));
    }

    [Fact]
    public void PopupMenuFocus_DoesNotRestoreWhenPreviousWindowIsMissingOrMatchesOwner()
    {
        Assert.False(PopupMenuFocus.ShouldRestore(true, IntPtr.Zero, Pigeon, Pigeon));
        Assert.False(PopupMenuFocus.ShouldRestore(true, Pigeon, Pigeon, Pigeon));
        Assert.False(PopupMenuFocus.ShouldRestore(true, External, IntPtr.Zero, IntPtr.Zero));
    }

    [Fact]
    public void TopmostKeeper_SuspendIsRefCountedAndSafeOnDoubleDispose()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var keeper = new TopmostKeeper();
        Assert.False(keeper.IsSuspended);

        var outer = keeper.Suspend();
        Assert.True(keeper.IsSuspended);

        var inner = keeper.Suspend();
        Assert.True(keeper.IsSuspended);

        inner.Dispose();
        inner.Dispose();
        Assert.True(keeper.IsSuspended);

        outer.Dispose();
        Assert.False(keeper.IsSuspended);
    }

    [Fact]
    public void PopupMenu_InvalidItemId_ThrowsBeforeShowingMenu()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            _ = PopupMenu.Show(IntPtr.Zero, 0, 0, [new MenuItem(0, "Bad")]);
            Assert.Fail("Ожидалось ArgumentOutOfRangeException.");
        }
        catch (ArgumentOutOfRangeException)
        {
        }
    }

    [Fact]
    public void OverlayWindow_TakeDisplayChange_IsSetByWmDisplayChangeAndClearedOnRead()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var overlay = new OverlayWindow($"PigeonDisplayChangeTest_{Guid.NewGuid():N}", clickThrough: true);
        Assert.False(overlay.TakeDisplayChange());

        SendMessageW(overlay.Handle, 0x007E, IntPtr.Zero, IntPtr.Zero);

        Assert.True(overlay.TakeDisplayChange());
        Assert.False(overlay.TakeDisplayChange());
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
