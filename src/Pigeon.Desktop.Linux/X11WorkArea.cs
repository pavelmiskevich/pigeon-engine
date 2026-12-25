using Pigeon.World.Desktop.Capabilities;

namespace Pigeon.Desktop.Linux;

/// <summary>
/// Чем оказалось чтение рабочей области по EWMH: отсутствие <c>_NET_WORKAREA</c>, отсутствие
/// <c>_NET_CURRENT_DESKTOP</c> и индекс за массивом — разные случаи, и отчёт обязан называть
/// каждый своей причиной, а не одной общей оценкой (#102, замечание ревью).
/// </summary>
internal enum WorkAreaState
{
    /// <summary>Прямоугольник активного стола.</summary>
    ForActiveDesktop,

    /// <summary>Оконный менеджер не дал <c>_NET_WORKAREA</c> (или дал неполный набор чисел).</summary>
    NoWorkAreaProperty,

    /// <summary>Оконный менеджер не дал <c>_NET_CURRENT_DESKTOP</c>.</summary>
    NoCurrentDesktop,

    /// <summary><c>_NET_CURRENT_DESKTOP</c> указывает за пределы массива <c>_NET_WORKAREA</c>.</summary>
    DesktopOutOfRange,
}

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
    /// её причину называет состояние.
    /// </summary>
    public static (PixelRect? Area, WorkAreaState State) ForDesktop(nuint[] workArea, nuint[] currentDesktop)
    {
        // Сначала число столов вообще без приведения индекса к int: на 64-битном Linux nuint
        // старшие биты при сужении теряются (1 << 32 становится нулём), а (индекс + 1) * 4
        // переполняется в отрицательное число и читает за пределами массива (#102, замечание ревью).
        var desktopCount = workArea.Length / ValuesPerDesktop;
        if (desktopCount == 0)
        {
            return (null, WorkAreaState.NoWorkAreaProperty);
        }

        var isForActiveDesktop = currentDesktop.Length > 0 && currentDesktop[0] < (nuint)desktopCount;
        // Индекс заведомо меньше desktopCount, а тот не превышает длину массива, — приведение безопасно.
        var index = isForActiveDesktop ? (int)currentDesktop[0] : 0;
        var area = new PixelRect(
            (int)workArea[index * ValuesPerDesktop],
            (int)workArea[index * ValuesPerDesktop + 1],
            (int)workArea[index * ValuesPerDesktop + 2],
            (int)workArea[index * ValuesPerDesktop + 3]);
        var state = isForActiveDesktop
            ? WorkAreaState.ForActiveDesktop
            : currentDesktop.Length == 0
                ? WorkAreaState.NoCurrentDesktop
                : WorkAreaState.DesktopOutOfRange;
        return (area, state);
    }

    /// <summary>
    /// Что сказать в примечании C5 о рабочей области: у каждого состояния своя причина, и отчёт
    /// не должен твердить «не дал _NET_CURRENT_DESKTOP», когда свойство <c>_NET_WORKAREA</c> отсутствует
    /// вовсе или индекс вышел за массив (#102, замечание ревью). При нескольких мониторах добавляет,
    /// что прямоугольник — общая оценка на виртуальный экран. Null — когда добавлять нечего.
    /// </summary>
    public static string? FormatLimitationNote(WorkAreaState state, int monitorCount)
    {
        string? reason = state switch
        {
            WorkAreaState.ForActiveDesktop => null,
            WorkAreaState.NoWorkAreaProperty => "рабочей области нет: оконный менеджер не дал _NET_WORKAREA, остаются границы монитора",
            WorkAreaState.NoCurrentDesktop => "рабочая область — общая оценка: оконный менеджер не дал _NET_CURRENT_DESKTOP, взят первый стол",
            WorkAreaState.DesktopOutOfRange => "рабочая область — общая оценка: индекс текущего стола вышел за _NET_WORKAREA, взят первый стол",
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Неизвестное состояние рабочей области."),
        };

        if (state == WorkAreaState.NoWorkAreaProperty || monitorCount <= 1)
        {
            return reason;
        }

        var shared = "рабочая область — общий прямоугольник оконного менеджера на виртуальный экран, срезан по границы монитора";
        return reason is null ? shared : $"{reason}; прямоугольник общий для виртуального экрана и срезан по границы монитора";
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
