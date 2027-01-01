using Pigeon.World.Desktop.Capabilities;

namespace Pigeon.Desktop.MacOS;

/// <summary>Прямоугольник Quartz в общей сетке точек, до перевода размеров в пиксели.</summary>
public readonly record struct QuartzDisplay(PixelRect Points, double Scale, bool Primary);

public static class QuartzLayout
{
    public static int ValidPid(int value) => value > 0 ? value : 0;

    /// <summary>Соседний экран привязывается к общей кромке уже размещённого экрана.</summary>
    public static List<MonitorInfo> Arrange(IReadOnlyList<QuartzDisplay> displays)
    {
        ArgumentNullException.ThrowIfNull(displays);
        var ordered = displays.OrderByDescending(d => d.Primary).ToList();
        if (ordered.Count == 0 || !ordered[0].Primary ||
            ordered.Any(d => !double.IsFinite(d.Scale) || d.Scale <= 0 || d.Points.Width <= 0 || d.Points.Height <= 0))
        {
            return [];
        }

        var placed = new List<(QuartzDisplay Display, PixelRect Rect)>();
        var connected = true;
        while (ordered.Count != 0)
        {
            var found = false;
            for (var i = 0; i < ordered.Count; i++)
            {
                var display = ordered[i];
                var p = display.Points;
                if (!TryPixels(p.Width, display.Scale, out var width) || width <= 0 ||
                    !TryPixels(p.Height, display.Scale, out var height) || height <= 0)
                {
                    return [];
                }

                var size = new PixelRect(0, 0, width, height);
                PixelRect? candidate = null;
                if (display.Primary)
                {
                    candidate = !placed.Any(item => Overlaps(item.Rect, size)) ? size : null;
                }
                else
                {
                    foreach (var (parent, rect) in placed)
                    {
                        if (TryAttach(parent, rect, display, size, out var neighbor) &&
                            !placed.Any(item => Overlaps(item.Rect, neighbor)))
                        {
                            candidate = neighbor;
                            break;
                        }
                    }
                }

                if (candidate is not { } next)
                {
                    continue;
                }

                placed.Add((display, next));
                ordered.RemoveAt(i);
                found = true;
                break;
            }

            if (!found)
            {
                connected = false;
                break;
            }
        }

        if (!connected)
        {
            // Для однородного масштаба раскладка с зазором или касанием углом однозначна.
            var uniformScale = displays[0].Scale;
            if (displays.Any(d => d.Scale != uniformScale))
            {
                // Не объявляем L2 для смешанной раскладки, которую нельзя достоверно восстановить.
                return [];
            }

            return ArrangeUniform(displays, uniformScale);
        }

        return placed.Select(item => new MonitorInfo(item.Rect, item.Rect, item.Display.Scale, item.Display.Primary)).ToList();
    }

    public static bool TryRoundToInt(double value, out int result)
    {
        if (double.IsFinite(value))
        {
            var rounded = Math.Round(value);
            if (rounded is >= int.MinValue and <= int.MaxValue)
            {
                result = (int)rounded;
                return true;
            }
        }

        result = 0;
        return false;
    }

    private static bool TryPixels(int value, double scale, out int pixels) =>
        TryRoundToInt(value * scale, out pixels);

    private static List<MonitorInfo> ArrangeUniform(IReadOnlyList<QuartzDisplay> displays, double scale)
    {
        var primary = displays.First(d => d.Primary);
        var originX = primary.Points.X;
        var originY = primary.Points.Y;
        var result = new List<MonitorInfo>(displays.Count);
        foreach (var display in displays.OrderByDescending(d => d.Primary))
        {
            var p = display.Points;
            if (!TryPixels(p.X - originX, scale, out var x) ||
                !TryPixels(p.Y - originY, scale, out var y) ||
                !TryPixels(p.Width, scale, out var width) || width <= 0 ||
                !TryPixels(p.Height, scale, out var height) || height <= 0)
            {
                return [];
            }

            var rect = new PixelRect(x, y, width, height);
            if (result.Any(item => Overlaps(item.Bounds, rect)))
            {
                return [];
            }

            result.Add(new MonitorInfo(rect, rect, scale, display.Primary));
        }

        return result;
    }

    private static bool Overlaps(PixelRect a, PixelRect b) =>
        a.X < b.X + b.Width && b.X < a.X + a.Width && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;

    private static bool TryAttach(QuartzDisplay parent, PixelRect rect, QuartzDisplay display, PixelRect size, out PixelRect attached)
    {
        attached = default;
        var a = parent.Points;
        var p = display.Points;
        // Совмещаем начало общего участка. Отступ измеряется в масштабе того экрана, на котором он лежит.
        if (!TryPixels(p.X - a.X, p.X >= a.X ? parent.Scale : display.Scale, out var offsetX) ||
            !TryPixels(p.Y - a.Y, p.Y >= a.Y ? parent.Scale : display.Scale, out var offsetY) ||
            !TryAdd(rect.X, offsetX, out var x) ||
            !TryAdd(rect.Y, offsetY, out var y))
        {
            return false;
        }

        if (a.Y < p.Y + p.Height && p.Y < a.Y + a.Height)
        {
            if (p.X == a.X + a.Width && TryAdd(rect.X, rect.Width, out var right))
            {
                attached = size with { X = right, Y = y };
                return true;
            }

            if (p.X + p.Width == a.X && TrySubtract(rect.X, size.Width, out var left))
            {
                attached = size with { X = left, Y = y };
                return true;
            }
        }

        if (a.X < p.X + p.Width && p.X < a.X + a.Width)
        {
            if (p.Y == a.Y + a.Height && TryAdd(rect.Y, rect.Height, out var bottom))
            {
                attached = size with { X = x, Y = bottom };
                return true;
            }

            if (p.Y + p.Height == a.Y && TrySubtract(rect.Y, size.Height, out var top))
            {
                attached = size with { X = x, Y = top };
                return true;
            }
        }

        return false;
    }

    private static bool TryAdd(int left, int right, out int sum)
    {
        var value = (long)left + right;
        if (value is >= int.MinValue and <= int.MaxValue)
        {
            sum = (int)value;
            return true;
        }

        sum = 0;
        return false;
    }

    private static bool TrySubtract(int left, int right, out int diff)
    {
        var value = (long)left - right;
        if (value is >= int.MinValue and <= int.MaxValue)
        {
            diff = (int)value;
            return true;
        }

        diff = 0;
        return false;
    }
}
