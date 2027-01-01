using System.Runtime.Versioning;
using Pigeon.Common.Randomness;
using Pigeon.Core;
using Pigeon.Desktop.Windows;
using Pigeon.World.Desktop.Locomotion;
using Pigeon.World.Desktop.Perches;
using Pigeon.World.Desktop.Screen;

namespace Pigeon.Desktop;

/// <summary>До появления общего планировщика редких событий бюджет принадлежит сеансу хоста.</summary>
[SupportedOSPlatform("windows")]
internal sealed class NotificationVisits(nint pigeon, nint shadow, ulong seed)
{
    private readonly SurpriseBudget _budget = new();
    private readonly Pcg32 _random = new(seed, 0x4400);
    private TimeSpan _next;
    private TimeSpan _since;
    private NotificationPerch? _seen;
    private bool _tried;

    public FootingGone? Update(DesktopLocomotion motion, DesktopWorld world, TimeSpan now,
        bool enabled, bool quiet, int playfulness, IntentKind intent)
    {
        if (!enabled || quiet)
        {
            _budget.Observe(now, present: false, quiet);
            _seen = null;
            return motion.LeaveNotification(now, disappeared: false);
        }

        if (now < _next)
        {
            return null;
        }

        _next = now + TimeSpan.FromMilliseconds(200);
        var present = NotificationWindows.RecentlyActive();
        _budget.Observe(now, present, quiet);
        var monitor = motion.Body.Monitor is { } key ? world.Topology.Find(key) : null;
        if (monitor is null || !present || intent is IntentKind.Sleep or IntentKind.Flee ||
            (motion.Notification is null && !_budget.Available))
        {
            _seen = null;
            return motion.LeaveNotification(now, disappeared: false);
        }

        var windows = NotificationWindows.Snapshot(pigeon, shadow);
        var candidate = NotificationPerches.Find(monitor, windows, playfulness);
        if (candidate != _seen)
        {
            _seen = candidate;
            _since = now;
            _tried = false;
            return motion.LeaveNotification(now, disappeared: true);
        }

        if (candidate is null || now - _since >= TimeSpan.FromSeconds(10))
        {
            return motion.LeaveNotification(now, disappeared: false);
        }

        // Дожидаемся окончания выезда карточки. У каждого окна одна попытка.
        if (!_tried && now - _since >= TimeSpan.FromMilliseconds(300) && !motion.Body.IsAirborne)
        {
            _tried = true;
            if (_random.NextDouble() < candidate.Spot.Attractiveness && motion.VisitNotification(candidate.Surface))
            {
                _budget.TrySpend();
            }
        }

        return null;
    }
}
