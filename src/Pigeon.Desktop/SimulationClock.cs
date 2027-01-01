using Pigeon.Common.Time;

namespace Pigeon.Desktop;

/// <summary>Ускоряет только время симуляции. Тишина, запись, жесты и окна живут по обычным часам.</summary>
internal sealed class SimulationClock(IClock source) : IClock
{
    private TimeSpan _real = source.Elapsed;
    private TimeSpan _virtual;

    public int Speed { get; private set; } = 1;

    public TimeSpan Elapsed => At(source.Elapsed);

    private TimeSpan At(TimeSpan now)
    {
        var scaled = (Int128)(now - _real).Ticks * Speed + _virtual.Ticks;
        return TimeSpan.FromTicks((long)Int128.Min(scaled, long.MaxValue));
    }

    public void ChangeSpeed(int speed)
    {
        if (speed is not (1 or 2 or 4))
        {
            throw new ArgumentOutOfRangeException(nameof(speed));
        }

        var now = source.Elapsed;
        _virtual = At(now);
        _real = now;
        Speed = speed;
    }
}
