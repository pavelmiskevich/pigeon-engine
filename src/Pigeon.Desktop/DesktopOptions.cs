namespace Pigeon.Desktop;

/// <summary>Разобранные аргументы командной строки <c>Pigeon.Desktop</c>.</summary>
internal sealed record DesktopOptions(string? Sprites, string? Data, string? Measure)
{
    public static bool TryParse(string[] args, out DesktopOptions? options, out string? error)
    {
        ArgumentNullException.ThrowIfNull(args);

        string? sprites = null;
        string? data = null;
        string? measure = null;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "--sprites":
                    if (!TryReadValue(args, ref i, arg, out sprites, out error))
                    {
                        options = null;
                        return false;
                    }

                    break;
                case "--data":
                    if (!TryReadValue(args, ref i, arg, out data, out error))
                    {
                        options = null;
                        return false;
                    }

                    break;
                case "--measure":
                    if (!TryReadValue(args, ref i, arg, out measure, out error))
                    {
                        options = null;
                        return false;
                    }

                    break;
            }
        }

        options = new DesktopOptions(sprites, data, measure);
        error = null;
        return true;
    }

    public static bool HasSprites(string? directory) =>
        !string.IsNullOrWhiteSpace(directory)
        && Directory.Exists(directory)
        && File.Exists(Path.Combine(directory, "idle@1x.json"));

    private static bool TryReadValue(string[] args, ref int index, string name, out string? value, out string? error)
    {
        if (index + 1 >= args.Length)
        {
            value = null;
            error = $"Не указано значение параметра {name}.";
            return false;
        }

        var candidate = args[++index];
        if (string.IsNullOrWhiteSpace(candidate) || candidate.StartsWith("--", StringComparison.Ordinal))
        {
            value = null;
            error = $"Некорректное значение параметра {name}: «{candidate}».";
            return false;
        }

        value = candidate;
        error = null;
        return true;
    }
}
