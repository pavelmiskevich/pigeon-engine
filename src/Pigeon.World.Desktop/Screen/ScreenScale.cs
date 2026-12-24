namespace Pigeon.World.Desktop.Screen;

/// <summary>
/// Масштаб монитора — знаменатель почти всех расчётов Desktop World, а приходит он с экрана.
/// Экран же отдаёт его во время хотплага и смены DPI, когда снимок топологии может быть переходным,
/// поэтому там, где монитора под точкой нет или масштаб подозрителен, берут <see cref="Fallback"/>:
/// плохой снимок не должен превращаться в ∞-насесты, ∞-длительности перелётов и срывы
/// цикла хоста (#70). Сама топология такой масштаб не принимает — <see cref="MonitorState.Scale"/>.
/// </summary>
public static class ScreenScale
{
    /// <summary>Масштаб, когда экран его не дал: 1.0 = 96 DPI.</summary>
    public const double Fallback = 1.0;

    /// <summary>Масштаб монитора для расчёта под точкой; <c>null</c>, нуль, NaN или ∞ — <see cref="Fallback"/>.</summary>
    public static double Normalize(double? scale) =>
        scale is { } value && double.IsFinite(value) && value > 0 ? value : Fallback;
}
