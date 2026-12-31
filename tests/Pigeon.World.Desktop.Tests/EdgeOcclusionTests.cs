using System.Diagnostics;
using Pigeon.World.Desktop.Perches;

namespace Pigeon.World.Desktop.Tests;

public sealed class EdgeOcclusionTests
{
    private static readonly PixelBox[] OneScreen = [new(0, 0, 1920, 1040)];

    [Fact]
    public void LoneWindow_WholeEdgeIsVisible()
    {
        var spans = EdgeOcclusion.VisibleTopEdge(0, [new(100, 300, 900, 800)], OneScreen, clearance: 60, minLength: 50);

        Assert.Equal([new EdgeSpan(100, 900)], spans);
    }

    [Fact]
    public void WindowAbove_CutsItsProjection()
    {
        PixelBox[] windows = [new(400, 200, 600, 700), new(100, 300, 900, 800)];

        var spans = EdgeOcclusion.VisibleTopEdge(1, windows, OneScreen, clearance: 60, minLength: 50);

        Assert.Equal([new EdgeSpan(100, 400), new EdgeSpan(600, 900)], spans);
    }

    [Fact]
    public void WindowAboveButFarBelowTheEdge_DoesNotCut()
    {
        PixelBox[] windows = [new(400, 500, 600, 700), new(100, 300, 900, 800)];

        var spans = EdgeOcclusion.VisibleTopEdge(1, windows, OneScreen, clearance: 60, minLength: 50);

        Assert.Equal([new EdgeSpan(100, 900)], spans);
    }

    [Fact]
    public void WindowInTheClearanceBand_Cuts()
    {
        // Окно выше по z-order заканчивается прямо над кромкой: голубю там негде стоять.
        PixelBox[] windows = [new(400, 100, 600, 280), new(100, 300, 900, 800)];

        var spans = EdgeOcclusion.VisibleTopEdge(1, windows, OneScreen, clearance: 60, minLength: 50);

        Assert.Equal([new EdgeSpan(100, 400), new EdgeSpan(600, 900)], spans);
    }

    [Fact]
    public void WindowBelowInZOrder_DoesNotCut()
    {
        PixelBox[] windows = [new(100, 300, 900, 800), new(400, 200, 600, 700)];

        var spans = EdgeOcclusion.VisibleTopEdge(0, windows, OneScreen, clearance: 60, minLength: 50);

        Assert.Equal([new EdgeSpan(100, 900)], spans);
    }

    [Fact]
    public void ShortPieces_AreDropped()
    {
        PixelBox[] windows = [new(130, 200, 870, 700), new(100, 300, 900, 800)];

        var spans = EdgeOcclusion.VisibleTopEdge(1, windows, OneScreen, clearance: 60, minLength: 50);

        Assert.Empty(spans);
    }

    [Fact]
    public void EdgeTooCloseToScreenTop_IsNotAPerch()
    {
        var spans = EdgeOcclusion.VisibleTopEdge(0, [new(100, 20, 900, 800)], OneScreen, clearance: 60, minLength: 50);

        Assert.Empty(spans);
    }

    [Fact]
    public void EdgeAcrossTwoMonitors_IsOneSpan()
    {
        PixelBox[] screens = [new(0, 0, 1920, 1040), new(1920, 0, 5360, 1392)];

        var spans = EdgeOcclusion.VisibleTopEdge(0, [new(1500, 300, 2500, 800)], screens, clearance: 60, minLength: 50);

        Assert.Equal([new EdgeSpan(1500, 2500)], spans);
    }

    [Fact]
    public void EdgeOffScreen_IsClipped()
    {
        var spans = EdgeOcclusion.VisibleTopEdge(0, [new(-300, 300, 500, 800)], OneScreen, clearance: 60, minLength: 50);

        Assert.Equal([new EdgeSpan(0, 500)], spans);
    }

    /// <summary>Минимальный клиренс — это 0: кромка пригодна и без свободной полосы над ней.</summary>
    [Fact]
    public void ZeroClearance_StillGivesTheEdge()
    {
        var spans = EdgeOcclusion.VisibleTopEdge(0, [new(100, 300, 900, 800)], OneScreen, clearance: 0, minLength: 50);

        Assert.Equal([new EdgeSpan(100, 900)], spans);
    }

    /// <summary>Окно нулевой ширины ничего не закрывает, но резало кромку на два бесполезных куска.</summary>
    [Fact]
    public void ZeroWidthWindowAbove_DoesNotSplitTheEdge()
    {
        PixelBox[] windows = [new(500, 0, 500, 1000), new(460, 300, 540, 800)];

        var spans = EdgeOcclusion.VisibleTopEdge(1, windows, OneScreen, clearance: 60, minLength: 50);

        Assert.Equal([new EdgeSpan(460, 540)], spans);
    }

    /// <summary>Окно нулевой высоты внутри полосы клиренса не вырезает дыру в кромке.</summary>
    [Fact]
    public void ZeroHeightWindowAbove_DoesNotCutAHole()
    {
        PixelBox[] windows = [new(200, 150, 800, 150), new(100, 200, 900, 800)];

        var spans = EdgeOcclusion.VisibleTopEdge(1, windows, OneScreen, clearance: 60, minLength: 50);

        Assert.Equal([new EdgeSpan(100, 900)], spans);
    }

    /// <summary>Отрицательная ширина — это не окно: вычитание рождало перекрывающиеся отрезки.</summary>
    [Fact]
    public void NegativeWidthWindowAbove_DoesNotProduceOverlappingSpans()
    {
        PixelBox[] windows = [new(600, 0, 400, 1000), new(100, 300, 900, 800)];

        var spans = EdgeOcclusion.VisibleTopEdge(1, windows, OneScreen, clearance: 60, minLength: 50);

        Assert.Equal([new EdgeSpan(100, 900)], spans);
    }

    /// <summary>У вырожденного окна нет верхней кромки: ни насеста, ни обрубленного отрезка.</summary>
    [Fact]
    public void DegenerateTargetWindow_HasNoEdge()
    {
        Assert.Empty(EdgeOcclusion.VisibleTopEdge(0, [new(100, 300, 900, 300)], OneScreen, clearance: 60, minLength: 50));
        Assert.Empty(EdgeOcclusion.VisibleTopEdge(0, [new(500, 300, 500, 800)], OneScreen, clearance: 60, minLength: 50));
        Assert.Empty(EdgeOcclusion.VisibleTopEdge(0, [new(900, 300, 100, 800)], OneScreen, clearance: 60, minLength: 50));
    }

    /// <summary>
    /// Окно у верхней границы нижнего монитора: полоса клиренса переходит на верхний монитор,
    /// и это по-прежнему насест.
    /// </summary>
    [Fact]
    public void EdgeAcrossAVerticalMonitorSeam_IsOneSpan()
    {
        PixelBox[] stacked = [new(0, 0, 1920, 1080), new(0, 1080, 1920, 2160)];

        var spans = EdgeOcclusion.VisibleTopEdge(0, [new(200, 1100, 1200, 1800)], stacked, clearance: 60, minLength: 50);

        Assert.Equal([new EdgeSpan(200, 1200)], spans);
    }

    /// <summary>Стык по вертикали не отменяет обрезку по горизонтали: за краем стека насеста нет.</summary>
    [Fact]
    public void EdgeAcrossAVerticalMonitorSeam_IsClippedToTheStackWidth()
    {
        PixelBox[] stacked = [new(0, 0, 1000, 1080), new(0, 1080, 1000, 2160)];

        var spans = EdgeOcclusion.VisibleTopEdge(0, [new(-200, 1100, 1400, 1800)], stacked, clearance: 60, minLength: 50);

        Assert.Equal([new EdgeSpan(0, 1000)], spans);
    }

    /// <summary>Монитор, который накрывает полосу лишь частично, насеста не даёт — кромка обрезается.</summary>
    [Fact]
    public void PartiallyCoveringMonitor_DoesNotMakeTheEdgeAPerch()
    {
        PixelBox[] screens = [new(0, 0, 1000, 1040), new(1000, 300, 2000, 1200)];

        var spans = EdgeOcclusion.VisibleTopEdge(0, [new(400, 260, 1600, 800)], screens, clearance: 60, minLength: 50);

        Assert.Equal([new EdgeSpan(400, 1000)], spans);
    }

    /// <summary>Вырожденный «монитор» не делает кромку видимой и не режет её.</summary>
    [Fact]
    public void DegenerateScreen_IsIgnored()
    {
        PixelBox[] screens = [new(0, 0, 0, 1040), new(0, 0, 1920, 0), .. OneScreen];

        var spans = EdgeOcclusion.VisibleTopEdge(0, [new(100, 300, 900, 800)], screens, clearance: 60, minLength: 50);

        Assert.Equal([new EdgeSpan(100, 900)], spans);
    }

    [Fact]
    public void FiftyWindows_AllEdgesProducesValidSpans()
    {
        var windows = FiftySampleWindows();

        var first = AllEdges(windows);
        var second = AllEdges(windows);

        Assert.True(first > 0);
        Assert.Equal(first, second);
    }

    /// <summary>Бюджет S0.4: все кромки 50 окон — не дольше 1 мс (запускается последовательно через tools/ci/timing-budget.sh).</summary>
    [Fact(Explicit = true)]
    [Trait("Category", "TimingBudget")]
    public void FiftyWindows_AllEdgesUnderOneMillisecond()
    {
        var windows = FiftySampleWindows();

        for (var warm = 0; warm < 200; warm++)
        {
            AllEdges(windows);
        }

        const int runs = 200;
        var started = Stopwatch.GetTimestamp();
        for (var run = 0; run < runs; run++)
        {
            AllEdges(windows);
        }

        var perRun = Stopwatch.GetElapsedTime(started) / runs;
        Assert.True(perRun < TimeSpan.FromMilliseconds(1), $"Все кромки 50 окон: {perRun.TotalMilliseconds:0.000} мс.");
    }

    private static PixelBox[] FiftySampleWindows()
    {
        var random = new Random(1);
        return Enumerable.Range(0, 50).Select(_ =>
        {
            var x = random.Next(0, 1700);
            var y = random.Next(80, 900);
            return new PixelBox(x, y, x + random.Next(200, 900), y + random.Next(150, 600));
        }).ToArray();
    }

    private static int AllEdges(PixelBox[] windows)
    {
        var total = 0;
        for (var i = 0; i < windows.Length; i++)
        {
            total += EdgeOcclusion.VisibleTopEdge(i, windows, OneScreen, clearance: 60, minLength: 50).Count;
        }

        return total;
    }
}
