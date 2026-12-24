namespace Pigeon.SpriteBake;

/// <summary>
/// Аргументы запекания: один ключ — куда писать листы. Разбор строгий: кривой вызов обязан
/// остановить инструмент, а не молча выбрать каталог по умолчанию. Молчаливый переход к
/// <see cref="DefaultOutputDirectory"/> перезаписывал боевые листы, которые грузит приложение (#69).
/// </summary>
public sealed record BakeOptions(string OutputDirectory)
{
    /// <summary>Каталог, который грузит приложение; его меняет только намеренный запуск без ключей.</summary>
    public const string DefaultOutputDirectory = "assets/sprites/pigeon-black";

    /// <summary>Ключ с каталогом назначения.</summary>
    public const string OutputKey = "--out";

    /// <summary>Строка употребления — её печатает любая ошибка разбора.</summary>
    public const string Usage =
        "употребление: dotnet run --project tools/Pigeon.SpriteBake -c Release -- [--out <каталог> | --out=<каталог>]";

    /// <summary>Разбирает аргументы; кривые — <see cref="ArgumentException"/> с объяснением и употреблением.</summary>
    public static BakeOptions Parse(string[] args)
    {
        var output = (string?)null;

        for (var i = 0; i < args.Length; i++)
        {
            var argument = args[i];
            string? value;

            if (argument == OutputKey)
            {
                value = i + 1 < args.Length ? args[++i] : null;
            }
            else if (argument.StartsWith(OutputKey + "=", StringComparison.Ordinal))
            {
                value = argument[(OutputKey.Length + 1)..];
            }
            else
            {
                throw new ArgumentException($"Неизвестный параметр {argument}. {Usage}");
            }

            if (output is not null)
            {
                throw new ArgumentException($"Ключ {OutputKey} назван дважды — непонятно, куда писать листы. {Usage}");
            }

            output = Catalog(key: argument, value);
        }

        return new BakeOptions(output ?? DefaultOutputDirectory);
    }

    /// <summary>
    /// Каталог из <c>--out &lt;каталог&gt;</c> или <c>--out=&lt;каталог&gt;</c>. Пустое значение и
    /// значение, похожее на следующий ключ, — это забытое значение, а не имя каталога.
    /// </summary>
    private static string Catalog(string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Нет каталога для {key}. {Usage}");
        }

        return value;
    }
}
