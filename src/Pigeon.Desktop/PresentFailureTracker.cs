namespace Pigeon.Desktop;

/// <summary>
/// Учёт отказов <c>UpdateLayeredWindow</c> (#64): каждый отказ (с прореживанием повторов 1, 2, 4, 8…)
/// попадает в журнал хоста, а после серии отказов хост явно прячет окна вместо застывшего кадра и
/// ждёт удачного обновления (например, после разблокировки экрана или возврата RDP).
/// </summary>
internal sealed class PresentFailureTracker(HostLog log, int hideAfter = PresentFailureTracker.DefaultHideAfter)
{
    public const int DefaultHideAfter = 3;

    private int _consecutive;

    public int HideAfter { get; } = hideAfter > 0 ? hideAfter : throw new ArgumentOutOfRangeException(nameof(hideAfter));

    public int Consecutive => _consecutive;

    public bool IsHidden => _consecutive >= HideAfter;

    /// <summary>Фиксирует отказ; возвращает <c>true</c>, когда оверлей нужно держать явно скрытым.</summary>
    public bool OnFailure(int win32Error)
    {
        _consecutive++;
        if ((_consecutive & (_consecutive - 1)) == 0)
        {
            log.Warn(_consecutive == 1
                ? $"UpdateLayeredWindow отказал (код Win32 {win32Error})."
                : $"UpdateLayeredWindow снова отказал (код Win32 {win32Error}, подряд: {_consecutive}).");
        }

        if (_consecutive == HideAfter)
        {
            log.Warn($"Оверлей скрыт после {_consecutive} отказов UpdateLayeredWindow подряд; показ возобновится при удачном кадре.");
        }

        return IsHidden;
    }

    public void OnSuccess()
    {
        if (_consecutive == 0)
        {
            return;
        }

        log.Info($"Отрисовка оверлея восстановлена после {_consecutive} отказов UpdateLayeredWindow.");
        _consecutive = 0;
    }
}
