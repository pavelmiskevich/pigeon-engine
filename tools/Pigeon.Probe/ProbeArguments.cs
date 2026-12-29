using System.Diagnostics.CodeAnalysis;

namespace Pigeon.Probe;

/// <summary>Что попросили проверить.</summary>
/// <param name="Json">Отчёт в JSON вместо текста.</param>
/// <param name="X11">В Wayland-сессии проверять XWayland.</param>
/// <param name="World">Desktop World L2: поверхности экрана и affordances (только Windows).</param>
internal sealed record ProbeOptions(bool Json, bool X11, bool World);

internal static class ProbeArguments
{
    /// <summary>
    /// Разбирает аргументы: неизвестный флаг, флаг со значением (<c>--json=…</c>) или позиционный
    /// аргумент — ошибка, чтобы проба не вывела текстовый отчёт туда, где ждут JSON (#66).
    /// </summary>
    internal static bool TryParse(string[] args, [NotNullWhen(true)] out ProbeOptions? options, [NotNullWhen(false)] out string? error)
    {
        var json = false;
        var x11 = false;
        var world = false;
        foreach (var argument in args)
        {
            switch (argument)
            {
                case "--json":
                    json = true;
                    break;
                case "--x11":
                    x11 = true;
                    break;
                case "--world":
                    world = true;
                    break;
                default:
                    options = null;
                    error = $"неизвестный аргумент «{argument}»; доступны --json, --x11, --world";
                    return false;
            }
        }

        if (json && world)
        {
            options = null;
            error = "флаги --json и --world несовместимы: режим --world выводит только текстовый отчёт";
            return false;
        }

        options = new ProbeOptions(json, x11, world);
        error = null;
        return true;
    }
}
