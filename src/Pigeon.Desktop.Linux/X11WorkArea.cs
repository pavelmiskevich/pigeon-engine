using Pigeon.World.Desktop.Capabilities;

namespace Pigeon.Desktop.Linux;

/// <summary>
/// Геометрия рабочей области X11 по EWMH (§§3.6 и 3.9): <c>_NET_WORKAREA</c> хранит по прямоугольнику
/// на каждый виртуальный стол, активный стол задаёт <c>_NET_CURRENT_DESKTOP</c>. Общий прямоугольник
/// экрана монитору не отдаётся как есть — рабочая область укладывается в границы монитора (#102).
/// Чистая геометрия без Xlib: вызывающая проба передаёт уже прочитанные свойства.
/// </summary>
internal static class X11WorkArea
{
    private const int ValuesPerDesktop = 4;

    /// <summary>
    /// Прямоугольник активного стола из плоского массива CARDINAL (4 числа на стол).
    /// Когда стол не назван или вышел за массив, берётся первый — это общая оценка,
    /// о которой второй результат просит сказать в отчёте.
    /// </summary>
    public static (PixelRect? Area, bool IsForActiveDesktop) ForDesktop(nuint[] workArea, nuint[] currentDesktop)
    {
        var desktop = currentDesktop.Length > 0 ? (int)currentDesktop[0] : -1;
        var isForActiveDesktop = desktop >= 0 && (desktop + 1) * ValuesPerDesktop <= workArea.Length;
        var index = isForActiveDesktop ? desktop : 0;
        if (workArea.Length < (index + 1) * ValuesPerDesktop)
        {
            return (null, false);
        }

        var area = new PixelRect(
            (int)workArea[index * ValuesPerDesktop],
            (int)workArea[index * ValuesPerDesktop + 1],
            (int)workArea[index * ValuesPerDesktop + 2],
            (int)workArea[index * ValuesPerDesktop + 3]);
        return (area, isForActiveDesktop);
    }

    /// <summary>
    /// Рабочая область монитора: пересечение с прямоугольником стола. Без рабочей области
    /// или при выходе за монитор остаются границы монитора — голубь не должен уйти за край.
    /// </summary>
    public static PixelRect ForMonitor(PixelRect monitor, PixelRect? area)
    {
        if (area is not { } desktop)
        {
            return monitor;
        }

        var left = Math.Max(monitor.X, desktop.X);
        var top = Math.Max(monitor.Y, desktop.Y);
        var right = Math.Min(monitor.X + monitor.Width, desktop.X + desktop.Width);
        var bottom = Math.Min(monitor.Y + monitor.Height, desktop.Y + desktop.Height);

        return right - left <= 0 || bottom - top <= 0 ? monitor : new PixelRect(left, top, right - left, bottom - top);
    }
}
