using Pigeon.Common.Randomness;
using Pigeon.World.Abstractions;
using Pigeon.World.Desktop.Locomotion;
using Pigeon.World.Desktop.Perches;
using Pigeon.World.Desktop.Screen;

namespace Pigeon.World.Desktop.Tests;

public sealed class NotificationTests
{
    private static readonly NotificationWindow Card = new(12, new PixelBox(1930, 1300, 2540, 1500), true, true, true, false);

    [Fact]
    public void StackRequiresRoomForBodyAndLeavesCloseButtonFree()
    {
        var monitor = FakeDesktop.LaptopScreen();
        var above = Card with { Handle = 13, Box = new PixelBox(1930, 1080, 2540, 1296) };
        var selected = NotificationPerches.Find(monitor, [Card, above], 90);
        Assert.NotNull(selected);
        Assert.Equal(above.Handle, selected.Handle);
        Assert.True(selected.Surface.Right <= above.Box.Right - (54 * monitor.Scale));
        selected.Spot.Validate();
        Assert.True(selected.Spot.Attractiveness > NotificationPerches.Find(monitor, [above], 10)!.Spot.Attractiveness);
        var blocker = above with { Tool = false, NoActivate = false };
        Assert.Null(NotificationPerches.Find(monitor, [Card, blocker], 50));
    }

    [Fact]
    public void RejectsNormalWindowsAndCardsFarFromTheEdge()
    {
        var monitor = FakeDesktop.LaptopScreen();
        Assert.Null(NotificationPerches.Find(monitor, [Card with { Topmost = false }], 50));
        Assert.Null(NotificationPerches.Find(monitor, [Card with { Tool = false, NoActivate = false }], 50));
        Assert.Null(NotificationPerches.Find(monitor, [Card with { Box = new PixelBox(600, 1300, 1200, 1500) }], 50));
        Assert.NotNull(NotificationPerches.Find(monitor, [Card with { Tool = false, NoActivate = false, Shell = true }], 50));
    }

    [Fact]
    public void BudgetCountsOnlyActiveTimeAndQuietDisablesSurprises()
    {
        var budget = new SurpriseBudget();
        budget.Observe(TimeSpan.Zero, true, true);
        Assert.False(budget.TrySpend());
        budget.Observe(TimeSpan.Zero, true, false);
        Assert.True(budget.TrySpend());
        Assert.True(budget.TrySpend());
        Assert.True(budget.TrySpend());
        Assert.False(budget.TrySpend());
        budget.Observe(TimeSpan.FromHours(10), false, false);
        budget.Observe(TimeSpan.FromHours(11), true, false);
        Assert.False(budget.TrySpend());
        for (var i = 1; i <= 3600; i++)
        {
            budget.Observe(TimeSpan.FromHours(11) + TimeSpan.FromSeconds(i), true, false);
        }

        Assert.True(budget.TrySpend());
    }

    [Fact]
    public void LostNotificationStartsFlightInPlaceAndReportsExactlyOnce()
    {
        var world = new DesktopWorld(new FakeDesktop { Topology = FakeDesktop.LaptopOnly() }, FakeDesktop.FullProbe());
        world.Refresh();
        var motion = new DesktopLocomotion(world, new Pcg32(1, 2));
        motion.Update(TimeSpan.Zero);
        var seat = NotificationPerches.Find(FakeDesktop.LaptopScreen(), [Card], 90)!.Surface;
        Assert.True(motion.VisitNotification(seat));
        motion.Update(TimeSpan.Zero);
        Assert.Contains(seat, world.Surfaces);
        Assert.Empty(motion.OnWorldChanged(world.Refresh(), TimeSpan.FromMilliseconds(100)));
        Assert.Contains(seat, world.Surfaces);
        motion.Update(TimeSpan.FromSeconds(3));
        Assert.Empty(motion.OnWorldChanged(world.Refresh(), TimeSpan.FromSeconds(3)));
        Assert.Equal(Gait.Stand, motion.Body.Gait);
        Assert.Equal(seat.Y, motion.Body.Y);
        var before = motion.Body;
        var loss = motion.LeaveNotification(TimeSpan.FromSeconds(3), disappeared: true);
        Assert.DoesNotContain(seat, world.Surfaces);
        Assert.Equal(DisplacementReason.PlaceGone, loss?.Reason);
        Assert.Equal(Gait.Fly, motion.Body.Gait);
        Assert.Equal(before.X, motion.Body.X);
        Assert.Equal(before.Y, motion.Body.Y);
        Assert.Null(motion.LeaveNotification(TimeSpan.FromSeconds(3), disappeared: true));
        motion.Update(TimeSpan.FromSeconds(3));
        motion.Update(TimeSpan.FromSeconds(6));
        Assert.Equal(1516, motion.Body.Y);
    }
}
