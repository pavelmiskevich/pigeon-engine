namespace Pigeon.World.Desktop.Perches;

/// <summary>Прямоугольник окна или монитора в физических пикселях; Right и Bottom не включаются.</summary>
public readonly record struct PixelBox(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;

    public int Height => Bottom - Top;
}

/// <summary>Отрезок кромки [Start, End) по оси X.</summary>
public readonly record struct EdgeSpan(int Start, int End)
{
    public int Length => End - Start;
}

/// <summary>
/// Видимые участки верхних кромок окон с учётом z-order (ТЗ §11.4, MVP-0 S0.4). Участок кромки
/// пригоден для насеста, если над ним свободна полоса высотой <c>clearance</c> (там стоит голубь)
/// и он лежит на мониторе. Окна выше по z-order вырезают из кромки свои проекции на ось X.
/// </summary>
public static class EdgeOcclusion
{
    /// <param name="index">Номер окна в <paramref name="zOrderTopFirst"/>.</param>
    /// <param name="zOrderTopFirst">Видимые окна, верхнее первым.</param>
    /// <param name="screens">Мониторы.</param>
    /// <param name="clearance">Высота свободной полосы над кромкой.</param>
    /// <param name="minLength">Короче этого участок отбрасывается: голубь на нём не поместится.</param>
    public static IReadOnlyList<EdgeSpan> VisibleTopEdge(
        int index,
        IReadOnlyList<PixelBox> zOrderTopFirst,
        IReadOnlyList<PixelBox> screens,
        int clearance,
        int minLength)
    {
        ArgumentNullException.ThrowIfNull(zOrderTopFirst);
        ArgumentNullException.ThrowIfNull(screens);
        ArgumentOutOfRangeException.ThrowIfNegative(clearance);

        var window = zOrderTopFirst[index];
        if (window.Width <= 0 || window.Height <= 0)
        {
            // У вырожденного окна верхней кромки нет: насест на ней был бы точкой.
            return [];
        }

        var bandTop = window.Top - clearance;
        var bandBottom = window.Top + 1;

        var spans = EdgeOverScreens(window, screens, bandTop, bandBottom);
        for (var i = 0; i < index && spans.Count > 0; i++)
        {
            var above = zOrderTopFirst[i];

            // Окно нулевой или отрицательной ширины/высоты ничего не закрывает, но при вычитании
            // резало кромку на куски меньше minLength или рождало перекрывающиеся отрезки.
            if (above.Width <= 0 || above.Height <= 0)
            {
                continue;
            }

            if (above.Top < bandBottom && above.Bottom > bandTop)
            {
                spans = Subtract(spans, above.Left, above.Right);
            }
        }

        spans.RemoveAll(s => s.Length < minLength);
        return spans;
    }

    /// <summary>
    /// Часть кромки окна, над которой полоса клиренса целиком лежит на мониторах. Полоса может
    /// переходить с верхнего монитора на нижний, поэтому покрытие проверяется по горизонтальным
    /// промежуткам: их границы — края мониторов, а внутри промежутка накрывающий набор не меняется.
    /// </summary>
    private static List<EdgeSpan> EdgeOverScreens(PixelBox window, IReadOnlyList<PixelBox> screens, int bandTop, int bandBottom)
    {
        var covering = new List<PixelBox>(screens.Count);
        var bounds = new List<int>(2 * screens.Count + 2) { window.Left, window.Right };
        foreach (var screen in screens)
        {
            if (screen.Width <= 0 || screen.Height <= 0)
            {
                continue;
            }

            covering.Add(screen);
            bounds.Add(Math.Clamp(screen.Left, window.Left, window.Right));
            bounds.Add(Math.Clamp(screen.Right, window.Left, window.Right));
        }

        bounds.Sort();
        var spans = new List<EdgeSpan>(bounds.Count);
        for (var i = 1; i < bounds.Count; i++)
        {
            var start = bounds[i - 1];
            var end = bounds[i];
            if (end > start && CoversBand(covering, start, end, bandTop, bandBottom))
            {
                spans.Add(new EdgeSpan(start, end));
            }
        }

        return Merge(spans);
    }

    /// <summary>Покрыта ли полоса <c>[bandTop, bandBottom)</c> объединением экранов над <c>[start, end)</c>.</summary>
    private static bool CoversBand(List<PixelBox> screens, int start, int end, int bandTop, int bandBottom)
    {
        var bands = new List<(int Top, int Bottom)>(screens.Count);
        foreach (var screen in screens)
        {
            if (screen.Left > start || screen.Right < end)
            {
                continue;
            }

            var top = Math.Max(screen.Top, bandTop);
            var bottom = Math.Min(screen.Bottom, bandBottom);
            if (bottom > top)
            {
                bands.Add((top, bottom));
            }
        }

        bands.Sort((a, b) => a.Top.CompareTo(b.Top));
        var covered = bandTop;
        foreach (var (top, bottom) in bands)
        {
            if (top > covered)
            {
                return false;
            }

            // Границы экранов полуоткрыты, поэтому касание («до 1080» и «с 1080») — уже покрытие.
            covered = Math.Max(covered, bottom);
            if (covered >= bandBottom)
            {
                return true;
            }
        }

        return false;
    }

    private static List<EdgeSpan> Subtract(List<EdgeSpan> spans, int cutStart, int cutEnd)
    {
        var result = new List<EdgeSpan>(spans.Count + 1);
        foreach (var span in spans)
        {
            if (cutEnd <= span.Start || cutStart >= span.End)
            {
                result.Add(span);
                continue;
            }

            if (cutStart > span.Start)
            {
                result.Add(new EdgeSpan(span.Start, cutStart));
            }

            if (cutEnd < span.End)
            {
                result.Add(new EdgeSpan(cutEnd, span.End));
            }
        }

        return result;
    }

    private static List<EdgeSpan> Merge(List<EdgeSpan> spans)
    {
        if (spans.Count < 2)
        {
            return spans;
        }

        spans.Sort((a, b) => a.Start.CompareTo(b.Start));
        var merged = new List<EdgeSpan>(spans.Count) { spans[0] };
        for (var i = 1; i < spans.Count; i++)
        {
            var last = merged[^1];
            if (spans[i].Start <= last.End)
            {
                merged[^1] = last with { End = Math.Max(last.End, spans[i].End) };
            }
            else
            {
                merged.Add(spans[i]);
            }
        }

        return merged;
    }
}
