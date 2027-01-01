using Pigeon.Core;
using Pigeon.World.Desktop.Interaction;
using Pigeon.World.Desktop.Locomotion;
using Pigeon.World.Desktop.Screen;

namespace Pigeon.World.Desktop.Tests;

/// <summary>
/// Масштаб монитора — знаменатель почти всех расчётов Desktop World (ишью #70). Нуль давал
/// ∞-поверхность с насестом и <see cref="OverflowException"/> в длительности перелёта, NaN —
/// молча лишал монитор насестов и ронял цикл хоста на проверке курса. Плохой масштаб
/// не проходит ни на одном пути мира: топология, поверхности, настройки и проба проверяют его
/// на входе, а расчёты под точкой подменяют его масштаб по умолчанию.
/// </summary>
public sealed class MonitorScaleTests
{
    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void MonitorState_RejectsScaleItCannotDivideBy(double scale)
    {
        var error = Assert.Throws<ArgumentOutOfRangeException>(() => FakeDesktop.ExternalScreen(scale: scale));

        Assert.Equal("Scale", error.ParamName);
        // Ошибка называет монитор: по ключу видно, какой источник подмешал плохой масштаб.
        Assert.Contains("external", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0.25)]
    [InlineData(1.0)]
    [InlineData(1.75)]
    public void MonitorState_AcceptsScaleTheScreenReallyGives(double scale)
    {
        Assert.Equal(scale, FakeDesktop.ExternalScreen(scale: scale).Scale);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(double.NaN)]
    public void Topology_RejectsMonitorWithBadScale(double scale)
    {
        // Топология — вход мира: снять её с нулевым масштабом нельзя, значит ∞-насесты
        // не появятся ни в ScreenSurfaces, ни в решениях ядра.
        Assert.Throws<ArgumentOutOfRangeException>(() => FakeDesktop.TwoMonitors(externalScale: scale));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void MonitorState_RejectsScaleRewrittenByWith(double scale)
    {
        // with { Scale = ... } присваивает новое значение через сеттер, минуя инициализатор:
        // проверка обязана жить и в сеттере init, иначе копия монитора обходит защиту топологии.
        var monitor = FakeDesktop.ExternalScreen();

        var error = Assert.Throws<ArgumentOutOfRangeException>(() => monitor with { Scale = scale });

        Assert.Equal("Scale", error.ParamName);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(double.NaN)]
    public void Surface_RejectsScaleItCannotDivideBy(double scale)
    {
        // Surface — публичный тип: его LogicalLength тоже делит на масштаб.
        var error = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new Surface(new PlaceKey("desktop/external/floor"), SurfaceKind.Floor, FakeDesktop.External, 1080, 0, 1920, scale));

        Assert.Equal("Scale", error.ParamName);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Surface_RejectsScaleRewrittenByWith(double scale)
    {
        var surface = new Surface(new PlaceKey("desktop/external/floor"), SurfaceKind.Floor, FakeDesktop.External, 1080, 0, 1920, 1.0);

        var error = Assert.Throws<ArgumentOutOfRangeException>(() => surface with { Scale = scale });

        Assert.Equal("Scale", error.ParamName);
    }

    [Fact]
    public void Compute_KeepsSurfacesFiniteAtTheSmallestUsableScale()
    {
        // 0.25 — самый мелкий из допустимых масштабов: 1920 физических пикселей дают 7680
        // логических, поверхность остаётся конечной и годной для насеста.
        var topology = new DesktopTopology([FakeDesktop.ExternalScreen(scale: 0.25)], [], TaskbarsKnown: false);

        var surface = Assert.Single(ScreenSurfaces.Compute(topology));

        Assert.True(double.IsFinite(surface.LogicalLength));
        Assert.Equal(1920 / 0.25, surface.LogicalLength);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0.0)]
    [InlineData(-2.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void ScreenScale_ReplacesMissingScaleWithFallback(double? scale)
    {
        Assert.Equal(1.0, ScreenScale.Normalize(scale));
    }

    [Theory]
    [InlineData(0.25)]
    [InlineData(1.75)]
    public void ScreenScale_KeepsScaleOfTheMonitorUnderThePoint(double scale)
    {
        Assert.Equal(scale, ScreenScale.Normalize(scale));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(double.NaN)]
    public void LocomotionSettings_RejectsFlySpeedInItsOwnDenominator(double flySpeed)
    {
        var error = Assert.Throws<ArgumentOutOfRangeException>(() => new LocomotionSettings(FlySpeed: flySpeed));

        Assert.Equal("FlySpeed", error.ParamName);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void LocomotionSettings_RejectsFlySpeedRewrittenByWith(double flySpeed)
    {
        var settings = LocomotionSettings.Default;

        var error = Assert.Throws<ArgumentOutOfRangeException>(() => settings with { FlySpeed = flySpeed });

        Assert.Equal("FlySpeed", error.ParamName);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(double.PositiveInfinity)]
    public void LocomotionSettings_RejectsSizeOnScreenInItsOwnDenominator(double sizeOnScreen)
    {
        var error = Assert.Throws<ArgumentOutOfRangeException>(() => new LocomotionSettings(SizeOnScreen: sizeOnScreen));

        Assert.Equal("SizeOnScreen", error.ParamName);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void LocomotionSettings_RejectsSizeOnScreenRewrittenByWith(double sizeOnScreen)
    {
        var settings = LocomotionSettings.Default;

        var error = Assert.Throws<ArgumentOutOfRangeException>(() => settings with { SizeOnScreen = sizeOnScreen });

        Assert.Equal("SizeOnScreen", error.ParamName);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(double.NaN)]
    public void CursorSettings_RejectsScarySpeedInItsOwnDenominator(double scarySpeed)
    {
        var error = Assert.Throws<ArgumentOutOfRangeException>(() => new CursorSettings(ScarySpeed: scarySpeed));

        Assert.Equal("ScarySpeed", error.ParamName);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void CursorSettings_RejectsScarySpeedRewrittenByWith(double scarySpeed)
    {
        var settings = CursorSettings.Default;

        var error = Assert.Throws<ArgumentOutOfRangeException>(() => settings with { ScarySpeed = scarySpeed });

        Assert.Equal("ScarySpeed", error.ParamName);
    }

    [Fact]
    public void ObserveCursor_TakesTheScaleOfTheMonitorUnderThePigeon()
    {
        // Путь из ишью: масштаб монитора уходил в CursorPresence.Observe, где единственная
        // защита превращала плохую топологию в необработанное исключение цикла хоста.
        var desktop = new FakeDesktop { Topology = FakeDesktop.TwoMonitors() };
        var world = new DesktopWorld(desktop, FakeDesktop.FullProbe());
        world.Refresh();

        var arrived = world.ObserveCursor((100, 1516), (100, 1516), TimeSpan.FromSeconds(1));

        Assert.True(arrived);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void ObserveCursor_RejectsScaleItCannotDivideBy(double scale)
    {
        // ThrowIfNegativeOrZero пропускал ∞: любое расстояние становилось нулём и курсор
        // замечался всегда. Масштаб проверяется тем же общим стражем, что и топология (#70).
        var cursor = new CursorPresence();

        var error = Assert.Throws<ArgumentOutOfRangeException>(() => cursor.Observe((100, 1516), (100, 1516), scale, TimeSpan.Zero));

        Assert.Equal("scale", error.ParamName);
    }
}
