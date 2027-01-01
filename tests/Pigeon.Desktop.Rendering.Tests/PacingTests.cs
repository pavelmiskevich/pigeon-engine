namespace Pigeon.Desktop.Rendering.Tests;

/// <summary>Темп цикла хоста: когда просыпаться и когда идти за композицией DWM (ТЗ §37, #48).</summary>
public sealed class PacingTests
{
    private static readonly TimeSpan Now = TimeSpan.FromSeconds(100);
    private static readonly TimeSpan Refresh = Now + TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan Poll = Now + TimeSpan.FromMilliseconds(500);

    [Fact]
    public void WithoutAFrame_StaleFrameChangeDoesNotWakeTheLoopAtOnce()
    {
        // Окно спрятали: смена кадра так и осталась в прошлом.
        var pace = FramePacing.Next(hasFrame: false, animating: false, nextChange: Now - TimeSpan.FromSeconds(30), Refresh, Poll, Now);

        Assert.False(pace.AwaitComposition);
        Assert.Equal(Poll, pace.Wake);
    }

    [Fact]
    public void WithoutAFrame_MovementDoesNotRunAt60Hz()
    {
        // Голубь идёт, но окна нет (режим тишины) — кадры рисовать некуда.
        var pace = FramePacing.Next(hasFrame: false, animating: true, nextChange: Now, Refresh, Poll, Now);

        Assert.False(pace.AwaitComposition);
        Assert.Equal(Poll, pace.Wake);
    }

    [Fact]
    public void WithoutAFrame_WorldRefreshComesFirstWhenItIsSooner()
    {
        var refresh = Now + TimeSpan.FromMilliseconds(200);

        var pace = FramePacing.Next(hasFrame: false, animating: false, nextChange: Now - TimeSpan.FromSeconds(1), refresh, Poll, Now);

        Assert.Equal(refresh, pace.Wake);
    }

    [Fact]
    public void Moving_FollowsComposition()
    {
        var pace = FramePacing.Next(hasFrame: true, animating: true, nextChange: Now, Refresh, Poll, Now);

        Assert.True(pace.AwaitComposition);
    }

    [Fact]
    public void Standing_SleepsUntilTheNextFrameOfTheClip()
    {
        var change = Now + TimeSpan.FromMilliseconds(120);

        var pace = FramePacing.Next(hasFrame: true, animating: false, change, Refresh, Poll, Now);

        Assert.False(pace.AwaitComposition);
        Assert.Equal(change, pace.Wake);
    }

    [Fact]
    public void Standing_NeverWakesInThePast()
    {
        var pace = FramePacing.Next(hasFrame: true, animating: false, nextChange: Now - TimeSpan.FromSeconds(1), Refresh, Poll, Now);

        Assert.Equal(Now, pace.Wake);
    }

    [Fact]
    public void Standing_PollIsTheLongestSleep()
    {
        var pace = FramePacing.Next(hasFrame: true, animating: false, nextChange: Now + TimeSpan.FromSeconds(10), Refresh, Poll, Now);

        Assert.Equal(Poll, pace.Wake);
    }

    [Fact]
    public void RestingAfterPeckEnds_TransitionsToMotionAndDrawsImmediately()
    {
        using var sheets = new TestSheets();
        using var library = new SpriteLibrary(sheets.Directory);
        var movingFrame = TimeSpan.FromMilliseconds(1000.0 / 60);
        var schedule = new FrameSchedule(movingFrame);
        var player = new ClipPlayer();
        var t0 = TimeSpan.Zero;
        var peck = library.Get("peck", 1, t0);
        player.Play("peck", t0);

        var tEnd = TimeSpan.FromMilliseconds(200);
        var index = player.FrameAt(peck, tEnd);
        var clipNext = player.NextChange(peck, tEnd);
        Assert.Equal(TimeSpan.MaxValue, clipNext);

        var peckFrame = new StageFrame("peck", 100, 100, 100, false, 1.0, 0.0, t0, 0.0);
        Assert.True(schedule.Step((peckFrame, index), default, animating: false, clipNext, tEnd));
        Assert.Equal(TimeSpan.MaxValue, schedule.NextChange);

        var tWait = TimeSpan.FromMilliseconds(220);
        Assert.False(schedule.Step((peckFrame, index), (peckFrame, index), animating: false, player.NextChange(peck, tWait), tWait));
        var restPace = FramePacing.Next(true, false, schedule.NextChange, tWait + TimeSpan.FromSeconds(2), tWait + TimeSpan.FromMilliseconds(500), tWait);
        Assert.False(restPace.AwaitComposition);
        Assert.Equal(tWait + TimeSpan.FromMilliseconds(500), restPace.Wake);

        // Взяли в руки или начался полёт после окончания клипа peck (#96).
        var tMove = TimeSpan.FromMilliseconds(250);
        var flyFrame = peckFrame with { Clip = "fly", ClipStarted = tMove };
        Assert.True(schedule.Step((flyFrame, 0), (peckFrame, index), animating: true, TimeSpan.Zero, tMove));
        Assert.Equal(tMove + movingFrame, schedule.NextChange);
        Assert.True(FramePacing.Next(true, true, schedule.NextChange, tMove + TimeSpan.FromSeconds(2), tMove + TimeSpan.FromMilliseconds(500), tMove).AwaitComposition);

        Assert.False(schedule.Step((flyFrame, 0), (flyFrame, 0), animating: true, TimeSpan.Zero, tMove + TimeSpan.FromMilliseconds(5)));
        Assert.True(schedule.Step((flyFrame, 0), (flyFrame, 0), animating: true, TimeSpan.Zero, tMove + movingFrame));
        Assert.Equal(tMove + movingFrame + movingFrame, schedule.NextChange);
    }

    [Fact]
    public void RestingDuringLoopingClip_TransitionsToMotionWithoutWaitingForClipBoundary()
    {
        var movingFrame = TimeSpan.FromMilliseconds(1000.0 / 60);
        var schedule = new FrameSchedule(movingFrame);
        var t = TimeSpan.FromSeconds(5);
        var idleFrame = new StageFrame("idle", 10, 20, 20, false, 1.0, 0.0, t, 0.0);

        Assert.True(schedule.Step((idleFrame, 0), default, animating: false, t + TimeSpan.FromMilliseconds(100), t));
        Assert.Equal(t + TimeSpan.FromMilliseconds(100), schedule.NextChange);

        var tMove = t + TimeSpan.FromMilliseconds(10);
        var flyFrame = idleFrame with { Clip = "fly", ClipStarted = tMove };
        Assert.True(schedule.Step((flyFrame, 0), (idleFrame, 0), animating: true, TimeSpan.Zero, tMove));
        Assert.Equal(tMove + movingFrame, schedule.NextChange);
    }

    [Fact]
    public void RestingWithoutChange_DoesNotRedrawUntilFrameOrStageChanges()
    {
        var schedule = new FrameSchedule(TimeSpan.FromMilliseconds(1000.0 / 60));
        var t = TimeSpan.FromSeconds(1);
        var frame = new StageFrame("idle", 10, 20, 20, false, 1.0, 0.0, t, 0.0);

        Assert.True(schedule.Step((frame, 0), default, animating: false, t + TimeSpan.FromMilliseconds(100), t));
        Assert.False(schedule.Step((frame, 0), (frame, 0), animating: false, t + TimeSpan.FromMilliseconds(100), t + TimeSpan.FromMilliseconds(20)));
        Assert.True(schedule.Step((frame, 1), (frame, 0), animating: false, t + TimeSpan.FromMilliseconds(200), t + TimeSpan.FromMilliseconds(100)));
        Assert.True(schedule.Step((frame with { AnchorX = 11 }, 1), (frame, 1), animating: false, t + TimeSpan.FromMilliseconds(200), t + TimeSpan.FromMilliseconds(120)));
    }

    [Fact]
    public void UnconfirmedRestingFrame_IsRetriedEvenWhenClipHasEnded()
    {
        var schedule = new FrameSchedule(TimeSpan.FromMilliseconds(1000.0 / 60));
        var frame = new StageFrame("peck", 10, 20, 20, false, 1.0, 0.0, TimeSpan.Zero, 0.0);

        Assert.True(schedule.Step((frame, 1), (frame, 0), animating: false, TimeSpan.MaxValue, TimeSpan.Zero));
        // Вывод сорвался, подтверждения нет. Повтор нужен и без смены сцены или клипа.
        Assert.True(schedule.Step((frame, 1), (frame, 0), animating: false, TimeSpan.MaxValue, TimeSpan.FromSeconds(1)));
        Assert.False(schedule.Step((frame, 1), (frame, 1), animating: false, TimeSpan.MaxValue, TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void HiddenDuringMotion_ReappearsImmediatelyBeforePreviousDeadline()
    {
        var movingFrame = TimeSpan.FromMilliseconds(1000.0 / 60);
        var schedule = new FrameSchedule(movingFrame);
        var t = TimeSpan.FromSeconds(2);
        var flyFrame = new StageFrame("fly", 50, 50, 50, false, 1.0, 0.0, t, 0.0);

        Assert.True(schedule.Step((flyFrame, 0), default, animating: true, TimeSpan.Zero, t));
        var tAppear = t + TimeSpan.FromMilliseconds(5);
        Assert.True(schedule.Step((flyFrame, 0), default, animating: true, TimeSpan.Zero, tAppear));
        Assert.Equal(tAppear + movingFrame, schedule.NextChange);
    }
}
