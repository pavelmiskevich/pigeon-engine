namespace Pigeon.Desktop.Rendering;

/// <summary>Как ждать до следующего оборота цикла хоста.</summary>
/// <param name="AwaitComposition">Ждать композиции DWM — кадры идут с частотой экрана.</param>
/// <param name="Wake">Иначе — спать до этого момента (не раньше «сейчас»), если не придёт сообщение.</param>
public readonly record struct Pace(bool AwaitComposition, TimeSpan Wake);

/// <summary>
/// Темп цикла хоста (ТЗ §37): в движении кадры идут по композиции, на месте процесс спит до смены
/// кадра клипа, опроса экрана или опроса курсора. Без кадра — окно спрятано или голубь за краем —
/// ни смена кадра, ни движение цикл не будят: рисовать некуда (#48).
/// </summary>
public static class FramePacing
{
    /// <param name="hasFrame">Голубь виден, и у цикла есть что рисовать.</param>
    /// <param name="animating">Голубь движется или меняет размер — кадры нужны 60 раз в секунду.</param>
    /// <param name="nextChange">Когда сменится кадр клипа; без кадра не учитывается.</param>
    /// <param name="nextRefresh">Когда опросить мониторы и поверхности экрана.</param>
    /// <param name="pollAt">Дольше этого не спать: курсор, симуляция и конец «скрыт на час».</param>
    public static Pace Next(bool hasFrame, bool animating, TimeSpan nextChange, TimeSpan nextRefresh, TimeSpan pollAt, TimeSpan now)
    {
        if (hasFrame && animating)
        {
            return new Pace(AwaitComposition: true, now);
        }

        var wake = nextRefresh < pollAt ? nextRefresh : pollAt;
        if (hasFrame && nextChange < wake)
        {
            wake = nextChange;
        }

        return new Pace(AwaitComposition: false, wake > now ? wake : now);
    }
}

/// <summary>
/// Когда перерисовывать кадр голубя и когда ждать следующего кадра (#96):
/// на месте — только при смене сцены или кадра клипа, с пересчётом срока следующей смены;
/// в движении — по расписанию 60 Гц, а сам переход из покоя или скрытого состояния в движение
/// рисует актуальный кадр сразу и запускает новый отсчёт, не наследуя <see cref="TimeSpan.MaxValue"/>
/// от доигравшего клипа вроде <c>peck</c>.
/// </summary>
public sealed class FrameSchedule
{
    private readonly TimeSpan _movingFrame;
    private StageFrame? _shown;
    private int _shownFrame = -1;
    private bool _wasAnimating;
    private TimeSpan _nextChange;

    public FrameSchedule(TimeSpan movingFrame)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(movingFrame, TimeSpan.Zero);
        _movingFrame = movingFrame;
    }

    public TimeSpan NextChange => _nextChange;

    public bool HasShown => _shown is not null;

    /// <summary>Окно скрыто: следующий видимый кадр нарисуется сразу.</summary>
    public void Hide()
    {
        _shown = null;
        _shownFrame = -1;
        _wasAnimating = false;
    }

    /// <summary>
    /// Решает, нужно ли рисовать кадр <paramref name="current"/> с индексом <paramref name="frameIndex"/>
    /// в момент <paramref name="now"/>, и обновляет <see cref="NextChange"/>.
    /// </summary>
    /// <param name="clipNextChange">Когда сменится кадр клипа по <see cref="ClipPlayer.NextChange"/>; используется в покое.</param>
    public bool Step(StageFrame current, int frameIndex, bool animating, TimeSpan clipNextChange, TimeSpan now)
    {
        var enteredMotion = animating && !_wasAnimating;
        var due = animating
            ? enteredMotion || now >= _nextChange
            : current != _shown || frameIndex != _shownFrame;

        if (due)
        {
            _shown = current;
            _shownFrame = frameIndex;
        }

        if (!animating)
        {
            _nextChange = clipNextChange;
        }
        else if (enteredMotion)
        {
            _nextChange = now + _movingFrame;
        }
        else if (due)
        {
            _nextChange = _nextChange <= TimeSpan.MaxValue - _movingFrame && _nextChange + _movingFrame > now
                ? _nextChange + _movingFrame
                : now + _movingFrame;
        }

        _wasAnimating = animating;
        return due;
    }
}
