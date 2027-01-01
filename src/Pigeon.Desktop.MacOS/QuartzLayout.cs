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
        while (ordered.Count != 0)
        {
            var found = false;
            for (var i = 0; i < ordered.Count; i++)
            {
                var display = ordered[i];
                var p = display.Points;
                var size = new PixelRect(0, 0, Pixels(p.Width, display.Scale), Pixels(p.Height, display.Scale));
                PixelRect? candidate = display.Primary ? size : null;
                foreach (var (parent, rect) in placed)
                {
                    var neighbor = Attach(parent, rect, p, size);
                    if (neighbor is not null)
                    {
                        candidate = neighbor;
                        break;
                    }
                }

                if (candidate is not { } next || placed.Any(item => Overlaps(item.Rect, next)))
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
                // Не объявляем L2 для раскладки, которую нельзя достоверно восстановить.
                return [];
            }
        }

        return placed.Select(item => new MonitorInfo(item.Rect, item.Rect, item.Display.Scale, item.Display.Primary)).ToList();
    }

    private static int Pixels(int value, double scale) => checked((int)Math.Round(value * scale));

    private static bool Overlaps(PixelRect a, PixelRect b) =>
        a.X < b.X + b.Width && b.X < a.X + a.Width && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;

    private static PixelRect? Attach(QuartzDisplay parent, PixelRect rect, PixelRect p, PixelRect size)
    {
        var a = parent.Points;
        // Совмещаем начало общего участка. Отступ измеряется в масштабе того экрана, на котором он лежит.
        var x = rect.X + Pixels(p.X - a.X, p.X >= a.X ? parent.Scale : (double)size.Width / p.Width);
        var y = rect.Y + Pixels(p.Y - a.Y, p.Y >= a.Y ? parent.Scale : (double)size.Height / p.Height);
        if (a.Y < p.Y + p.Height && p.Y < a.Y + a.Height)
        {
            if (p.X == a.X + a.Width)
            {
                return size with { X = rect.X + rect.Width, Y = y };
            }

            if (p.X + p.Width == a.X)
            {
                return size with { X = rect.X - size.Width, Y = y };
            }
        }

        if (a.X < p.X + p.Width && p.X < a.X + a.Width)
        {
            if (p.Y == a.Y + a.Height)
            {
                return size with { X = x, Y = rect.Y + rect.Height };
            }

            if (p.Y + p.Height == a.Y)
            {
                return size with { X = x, Y = rect.Y - size.Height };
            }
        }

        return null;
    }
}
