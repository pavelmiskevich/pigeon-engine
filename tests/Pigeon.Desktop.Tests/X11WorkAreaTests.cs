using Pigeon.Desktop.Linux;
using Pigeon.World.Desktop.Capabilities;

namespace Pigeon.Desktop.Tests;

/// <summary>
/// Рабочая область X11 по EWMH (ТЗ §2.3, ишью #102): <c>_NET_WORKAREA</c> содержит
/// прямоугольник на каждый виртуальный стол, активный стол задаёт <c>_NET_CURRENT_DESKTOP</c>.
/// Проба обязана брать прямоугольник активного стола и укладывать его в границы каждого монитора,
/// а не отдавать общий прямоугольник основному. Состояние различает отсутствие стола, выход
/// за массив и отсутствие свойства — примечание C5 не должно врать (замечание ревью #141).
/// </summary>
public sealed class X11WorkAreaTests
{
    // Пример из ишью: два монитора 1920×1080 рядом, панель снизу съедает 40 строк.
    private static readonly PixelRect LeftMonitor = new(0, 0, 1920, 1080);
    private static readonly PixelRect RightMonitor = new(1920, 0, 1920, 1080);

    // Стол 0: панель 40px снизу; стол 1: панель 60px сверху — разные отступы, как во втором случае ишью.
    private static readonly nuint[] TwoDesktops =
        Cards([0, 0, 3840, 1040, 0, 60, 3840, 1020]);

    [Fact]
    public void ForDesktop_TakesRectangleOfActiveDesktop()
    {
        var (area, state) = X11WorkArea.ForDesktop(TwoDesktops, Cards([1]));

        Assert.Equal(new PixelRect(0, 60, 3840, 1020), area);
        Assert.Equal(WorkAreaState.ForActiveDesktop, state);
    }

    [Fact]
    public void ForDesktop_FallsBackToFirstDesktopWithoutCurrentDesktop()
    {
        var (area, state) = X11WorkArea.ForDesktop(TwoDesktops, []);

        Assert.Equal(new PixelRect(0, 0, 3840, 1040), area);
        Assert.Equal(WorkAreaState.NoCurrentDesktop, state); // отчёт обязан назвать именно эту причину
    }

    [Fact]
    public void ForDesktop_FallsBackWhenIndexBeyondArray()
    {
        var (area, state) = X11WorkArea.ForDesktop(TwoDesktops, Cards([7]));

        Assert.Equal(new PixelRect(0, 0, 3840, 1040), area);
        Assert.Equal(WorkAreaState.DesktopOutOfRange, state);
    }

    [Fact]
    public void ForDesktop_HasNoRectangleWithoutFullFirstGroup()
    {
        var (area, _) = X11WorkArea.ForDesktop(Cards([0, 0, 3840]), []);

        Assert.Null(area);
    }

    // Гигантский индекс стола в _NET_CURRENT_DESKTOP: при сужении nuint до int старшие биты терялись
    // (1 << 32 превращалось в нулевой стол), а (desktop + 1) * 4 переполнялось в отрицательное число
    // и проваливалось в workArea[-4] с IndexOutOfRangeException.
    [Theory]
    [InlineData(0x2000_0000UL)]
    [InlineData(0x7FFF_FFFFUL)]
    [InlineData(1UL << 32)]
    [InlineData(0xFFFF_FFFFUL)]
    public void ForDesktop_HugeDesktopIndexFallsBackWithoutCrashOrTruncation(ulong desktop)
    {
        var (area, state) = X11WorkArea.ForDesktop(TwoDesktops, [(nuint)desktop]);

        Assert.Equal(new PixelRect(0, 0, 3840, 1040), area);
        Assert.Equal(WorkAreaState.DesktopOutOfRange, state);
    }

    [Fact]
    public void ForMonitor_CutsSharedAreaToOwnBounds()
    {
        var shared = new PixelRect(0, 0, 3840, 1040);

        // Из ишью: основному монитору не отдаётся ширина 3840 при физической 1920.
        Assert.Equal(new PixelRect(0, 0, 1920, 1040), X11WorkArea.ForMonitor(LeftMonitor, shared));
        Assert.Equal(new PixelRect(1920, 0, 1920, 1040), X11WorkArea.ForMonitor(RightMonitor, shared));
    }

    [Fact]
    public void ForMonitor_KeepsOwnBoundsWithoutArea()
    {
        Assert.Equal(RightMonitor, X11WorkArea.ForMonitor(RightMonitor, null));
    }

    [Fact]
    public void ForMonitor_KeepsOwnBoundsWithoutOverlap()
    {
        var farMonitor = new PixelRect(4000, 0, 1920, 1080);
        var areaOfFirstScreen = new PixelRect(0, 0, 1920, 1040);

        Assert.Equal(farMonitor, X11WorkArea.ForMonitor(farMonitor, areaOfFirstScreen));
    }

    [Fact]
    public void TwoMonitorsAndTwoDesktops_EachMonitorGetsActiveAreaInOwnBounds()
    {
        // Стол 1 активен: прямоугольник (0, 60, 3840, 1020) режется по каждому монитору.
        var (area, state) = X11WorkArea.ForDesktop(TwoDesktops, Cards([1]));
        Assert.Equal(WorkAreaState.ForActiveDesktop, state);

        Assert.Equal(new PixelRect(0, 60, 1920, 1020), X11WorkArea.ForMonitor(LeftMonitor, area));
        Assert.Equal(new PixelRect(1920, 60, 1920, 1020), X11WorkArea.ForMonitor(RightMonitor, area));

        // Переключение на стол 0 меняет выбранный прямоугольник — прежний код этого не умел.
        var (area0, _) = X11WorkArea.ForDesktop(TwoDesktops, Cards([0]));

        Assert.Equal(new PixelRect(0, 0, 1920, 1040), X11WorkArea.ForMonitor(LeftMonitor, area0));
        Assert.Equal(new PixelRect(1920, 0, 1920, 1040), X11WorkArea.ForMonitor(RightMonitor, area0));
    }

    // Примечание C5 обязано называть истинную причину, а не всегда «не дал _NET_CURRENT_DESKTOP».
    [Fact]
    public void FormatLimitationNote_SaysNoCurrentDesktopOnlyWhenItIsTheReason()
    {
        var note = X11WorkArea.FormatLimitationNote(WorkAreaState.NoCurrentDesktop, monitorCount: 1);

        Assert.Contains("_NET_CURRENT_DESKTOP", note);
        Assert.DoesNotContain("не дал _NET_WORKAREA", note);
    }

    [Fact]
    public void FormatLimitationNote_BlamesWorkAreaWhenThatPropertyIsMissing()
    {
        var note = X11WorkArea.FormatLimitationNote(WorkAreaState.NoWorkAreaProperty, monitorCount: 1);

        Assert.Contains("_NET_WORKAREA", note);
        Assert.Contains("не дал _NET_WORKAREA", note);
        Assert.DoesNotContain("_NET_CURRENT_DESKTOP", note);
    }

    [Fact]
    public void FormatLimitationNote_BlamesIndexWhenItEscapedTheArray()
    {
        var note = X11WorkArea.FormatLimitationNote(WorkAreaState.DesktopOutOfRange, monitorCount: 1);

        Assert.Contains("вышел за _NET_WORKAREA", note);
        Assert.DoesNotContain("не дал _NET_CURRENT_DESKTOP", note);
    }

    [Fact]
    public void FormatLimitationNote_IsSilentWhenActiveDesktopIsKnownOnOneMonitor()
    {
        Assert.Null(X11WorkArea.FormatLimitationNote(WorkAreaState.ForActiveDesktop, monitorCount: 1));
    }

    [Fact]
    public void FormatLimitationNote_WarnsSharedEstimateAcrossSeveralMonitorsWhenActive()
    {
        var note = X11WorkArea.FormatLimitationNote(WorkAreaState.ForActiveDesktop, monitorCount: 2);

        Assert.Contains("общий прямоугольник", note);
        Assert.Contains("срезан по границы монитора", note);
    }

    // Два монитора и общий оценочный прямоугольник: примечание говорит и про оценку, и про разрез по мониторам.
    [Fact]
    public void FormatLimitationNote_TwoMonitorsWithoutCurrentDesktopMentionBothCuts()
    {
        var note = X11WorkArea.FormatLimitationNote(WorkAreaState.NoCurrentDesktop, monitorCount: 2);

        Assert.Contains("общая оценка", note);
        Assert.Contains("срезан по границы монитора", note);
    }

    [Fact]
    public void FormatLimitationNote_TwoMonitorsWithIndexOutOfRangeMentionBothCuts()
    {
        var note = X11WorkArea.FormatLimitationNote(WorkAreaState.DesktopOutOfRange, monitorCount: 2);

        Assert.Contains("общая оценка", note);
        Assert.Contains("срезан по границы монитора", note);
    }

    // Для отсутствующего _NET_WORKAREA на нескольких мониторах про разрез говорить нечего — области нет.
    [Fact]
    public void FormatLimitationNote_MissingWorkAreaOnSeveralMonitorsDoesNotMentionCut()
    {
        var note = X11WorkArea.FormatLimitationNote(WorkAreaState.NoWorkAreaProperty, monitorCount: 2);

        Assert.Contains("не дал _NET_WORKAREA", note);
        Assert.DoesNotContain("срезан по границы монитора", note);
    }

    private static nuint[] Cards(int[] values) => [.. values.Select(v => (nuint)(long)v)];
}
