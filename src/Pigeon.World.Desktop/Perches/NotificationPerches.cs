using Pigeon.Core;
using Pigeon.World.Abstractions;
using Pigeon.World.Desktop.Screen;

namespace Pigeon.World.Desktop.Perches;

public readonly record struct NotificationWindow(long Handle, PixelBox Box, bool Topmost, bool Tool, bool NoActivate, bool Shell);

/// <summary>Дескриптор используется только при сверке очередного снимка. В память и журнал он не попадает.</summary>
public sealed record NotificationPerch(long Handle, Surface Surface, Affordance Spot);

public static class NotificationPerches
{
    public static NotificationPerch? Find(MonitorState monitor, IReadOnlyList<NotificationWindow> windows, int playfulness)
    {
        var scale = monitor.Scale;
        var area = monitor.WorkArea;
        var work = new PixelBox(area.X, area.Y, area.X + area.Width, area.Y + area.Height);
        var clearance = (int)Math.Ceiling(110 * scale);
        var width = (int)Math.Ceiling(146 * scale);
        var closeButton = (int)Math.Ceiling(54 * scale);
        foreach (var item in windows)
        {
            var box = item.Box;
            if (!item.Topmost || !(item.Tool || item.Shell || item.NoActivate) ||
                box.Width / scale is < 240 or > 520 || box.Height / scale is < 48 or > 240 ||
                box.Right > work.Right || work.Right - box.Right > 40 * scale ||
                box.Bottom > work.Bottom || work.Bottom - box.Bottom > 450 * scale ||
                box.Left < work.Left || box.Top - clearance < work.Top)
            {
                continue;
            }

            // В стопке зарезервировать место под всё тело даже над карточкой с низким z-order.
            // Обычное окно за уведомлением, например рабочий стол, не мешает посадке.
            var blockers = windows.Where(w => w.Handle != item.Handle && w.Topmost)
                .Select(w => w.Box).ToList();
            blockers.Add(box with { Right = box.Right - closeButton });
            var spans = EdgeOcclusion.VisibleTopEdge(blockers.Count - 1, blockers, [work], clearance, width);
            if (spans.Count == 0)
            {
                continue;
            }

            var best = spans.MaxBy(s => s.Length);
            var key = new PlaceKey("desktop/notification");
            var surface = new Surface(key, SurfaceKind.Notification, monitor.Key, box.Top, best.Start, best.End, scale);
            var spot = new Affordance(new AffordanceId(-44), key, AffordanceKind.PerchSpot,
                0.55 + 0.004 * Math.Clamp(playfulness, 0, 100), 0.25, TimeSpan.FromSeconds(1));
            return new NotificationPerch(item.Handle, surface, spot);
        }

        return null;
    }
}

/// <summary>Скользящий час активного присутствия. В паузе и тишине часы бюджета стоят.</summary>
public sealed class SurpriseBudget
{
    private readonly Queue<TimeSpan> _used = [];
    private TimeSpan _active;
    private TimeSpan? _last;
    private bool _allowed;

    public void Observe(TimeSpan now, bool present, bool quiet)
    {
        if (_allowed && present && !quiet && _last is { } last && now > last)
        {
            _active += TimeSpan.FromSeconds(Math.Min(1, (now - last).TotalSeconds));
        }

        _last = now;
        _allowed = present && !quiet;
        while (_used.TryPeek(out var start) && _active - start >= TimeSpan.FromHours(1))
        {
            _used.Dequeue();
        }
    }

    public bool Available => _allowed && _used.Count < 3;

    public bool TrySpend()
    {
        if (!Available)
        {
            return false;
        }

        _used.Enqueue(_active);
        return true;
    }
}
