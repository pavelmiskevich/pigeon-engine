using Pigeon.Desktop.Windows.Overlay;

namespace Pigeon.Desktop.Tests;

/// <summary>Правила TopmostKeeper и восстановления фокуса PopupMenu (#114).</summary>
public sealed class OverlayPopupTests
{
    private const uint EventSystemForeground = 0x0003;
    private const uint EventObjectShow = 0x8002;
    private static readonly IntPtr Pigeon = new(0x100);
    private static readonly IntPtr Shadow = new(0x200);
    private static readonly IntPtr External = new(0x300);
    private static readonly IntPtr Other = new(0x400);
    private static readonly IntPtr[] Own = [Shadow, Pigeon];

    [Fact]
    public void TopmostPolicy_IgnoresPopupMenuClass_EvenWhenTopmost()
    {
        Assert.False(TopmostPolicy.ShouldRaise(
            suspended: false,
            eventType: EventObjectShow,
            foregroundEventType: EventSystemForeground,
            objectId: 0,
            window: External,
            rootWindow: External,
            ownWindows: Own,
            eventThread: 2,
            ownerThread: 1,
            className: TopmostPolicy.PopupMenuClass,
            isTopmost: true));
    }

    [Fact]
    public void TopmostPolicy_IgnoresOwnThreadWindows()
    {
        Assert.False(TopmostPolicy.ShouldRaise(
            suspended: false,
            eventType: EventObjectShow,
            foregroundEventType: EventSystemForeground,
            objectId: 0,
            window: External,
            rootWindow: External,
            ownWindows: Own,
            eventThread: 42,
            ownerThread: 42,
            className: "CustomPopup",
            isTopmost: true));
    }

    [Fact]
    public void TopmostPolicy_IgnoresEventsWhileSuspended()
    {
        Assert.False(TopmostPolicy.ShouldRaise(
            suspended: true,
            eventType: EventObjectShow,
            foregroundEventType: EventSystemForeground,
            objectId: 0,
            window: External,
            rootWindow: External,
            ownWindows: Own,
            eventThread: 2,
            ownerThread: 1,
            className: "Toast",
            isTopmost: true));

        Assert.False(TopmostPolicy.ShouldRaise(
            suspended: true,
            eventType: EventSystemForeground,
            foregroundEventType: EventSystemForeground,
            objectId: 0,
            window: External,
            rootWindow: External,
            ownWindows: Own,
            eventThread: 2,
            ownerThread: 1,
            className: "Notepad",
            isTopmost: false));
    }

    [Fact]
    public void TopmostPolicy_IgnoresOwnWindows_ChildObjects_AndNonRootWindows()
    {
        Assert.False(TopmostPolicy.ShouldRaise(false, EventObjectShow, EventSystemForeground, 0, Pigeon, Pigeon, Own, 2, 1, "PigeonOverlay", true));
        Assert.False(TopmostPolicy.ShouldRaise(false, EventObjectShow, EventSystemForeground, 1, External, External, Own, 2, 1, "Toast", true));
        Assert.False(TopmostPolicy.ShouldRaise(false, EventObjectShow, EventSystemForeground, 0, External, Other, Own, 2, 1, "Toast", true));
        Assert.False(TopmostPolicy.ShouldRaise(false, EventObjectShow, EventSystemForeground, 0, IntPtr.Zero, IntPtr.Zero, Own, 2, 1, "Toast", true));
    }

    [Fact]
    public void TopmostPolicy_RaisesForExternalTopmostOrForegroundWindow()
    {
        Assert.True(TopmostPolicy.ShouldRaise(false, EventObjectShow, EventSystemForeground, 0, External, External, Own, 2, 1, "Toast", true));
        Assert.True(TopmostPolicy.ShouldRaise(false, EventSystemForeground, EventSystemForeground, 0, External, External, Own, 2, 1, "Notepad", false));
        Assert.False(TopmostPolicy.ShouldRaise(false, EventObjectShow, EventSystemForeground, 0, External, External, Own, 2, 1, "Notepad", false));
    }

    [Fact]
    public void PopupMenuFocus_RestoresPreviousWhenOwnerRemainsForegroundOrItemChosen()
    {
        Assert.True(PopupMenuFocus.ShouldRestore(activatedOwner: true, previous: External, owner: Pigeon, currentForeground: Pigeon, chosen: null));
        Assert.True(PopupMenuFocus.ShouldRestore(activatedOwner: true, previous: External, owner: Pigeon, currentForeground: Pigeon, chosen: 1));
        Assert.True(PopupMenuFocus.ShouldRestore(activatedOwner: true, previous: External, owner: Pigeon, currentForeground: Other, chosen: 2));
    }

    [Fact]
    public void PopupMenuFocus_DoesNotStealFocusWhenDismissedByClickingAnotherWindow()
    {
        Assert.False(PopupMenuFocus.ShouldRestore(activatedOwner: true, previous: External, owner: Pigeon, currentForeground: Other, chosen: null));
    }

    [Fact]
    public void PopupMenuFocus_DoesNotRestoreWhenOwnerWasNeverActivatedOrPreviousMatchesOwner()
    {
        Assert.False(PopupMenuFocus.ShouldRestore(activatedOwner: false, previous: External, owner: Pigeon, currentForeground: Pigeon, chosen: null));
        Assert.False(PopupMenuFocus.ShouldRestore(activatedOwner: true, previous: IntPtr.Zero, owner: Pigeon, currentForeground: Pigeon, chosen: 1));
        Assert.False(PopupMenuFocus.ShouldRestore(activatedOwner: true, previous: Pigeon, owner: Pigeon, currentForeground: Pigeon, chosen: 1));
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
}
