namespace Pigeon.World.City.Generation;

/// <param name="BlocksX">Кварталов по горизонтали.</param>
/// <param name="BlocksY">Кварталов по вертикали.</param>
/// <param name="MaxFloors">Предельная этажность в центре района.</param>
/// <param name="ParkOneIn">Примерно каждый N-й квартал — сквер без зданий.</param>
public sealed record CityGenerationSettings(int BlocksX, int BlocksY, int MaxFloors, int ParkOneIn)
{
    /// <summary>
    /// Максимум кварталов в сетке: 2048 × 2048 — это 16 МБ этажности. Массив длиннее
    /// <see cref="int.MaxValue"/> не существует, а индекс <c>y * BlocksX + x</c> и длина массива
    /// переполняются в <c>int</c> задолго до этого предела.
    /// </summary>
    public const int MaxCells = 2048 * 2048;

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(BlocksX, nameof(BlocksX));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(BlocksY, nameof(BlocksY));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxFloors, nameof(MaxFloors));
        ArgumentOutOfRangeException.ThrowIfLessThan(ParkOneIn, 2, nameof(ParkOneIn));

        // Площадь считается длинным типом: 65536 × 65536 в int сворачивается в ноль, и генератор
        // доходит до записи в массив нулевой длины вместо внятного отказа.
        var cells = (long)BlocksX * BlocksY;
        if (cells > MaxCells)
        {
            throw new ArgumentOutOfRangeException(
                $"{nameof(BlocksX)}, {nameof(BlocksY)}",
                FormattableString.Invariant(
                    $"Сетка {BlocksX} × {BlocksY} — это {cells} кварталов, максимум {MaxCells} (2048 × 2048)."));
        }
    }
}
