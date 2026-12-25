namespace Pigeon.World.Desktop;

/// <summary>
/// Знаменатели расчётов мира — масштаб, скорости, размер рисунка — обязаны быть конечными и
/// больше нуля: нуль даёт ∞-насесты и <see cref="OverflowException"/> в <see cref="TimeSpan"/>,
/// NaN молча обнуляет реакцию, ∞ делает величину недосягаемой (#70). Проверка живёт здесь, а не
/// в инициализаторах свойств: <c>with { … }</c> инициализатор не вызывает, поэтому вызывать
/// проверку обязан и сеттер <c>init</c>.
/// </summary>
internal static class Denominator
{
    /// <summary>Значение годно в знаменатель: конечно и больше нуля.</summary>
    public static bool IsUsable(double value) => double.IsFinite(value) && value > 0;

    /// <summary>Возвращает значение, годное в знаменатель; плохое — <see cref="ArgumentOutOfRangeException"/>.</summary>
    /// <param name="paramName">Имя параметра для ошибки: по нему видно, какая величина подведена.</param>
    /// <param name="what">Название величины: попадает в текст ошибки.</param>
    public static double Require(double value, string paramName, string what) =>
        IsUsable(value)
            ? value
            : throw new ArgumentOutOfRangeException(paramName, value, $"{what}: требуется конечное значение больше нуля.");
}
