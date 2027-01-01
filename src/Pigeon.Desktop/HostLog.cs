using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Pigeon.Desktop;

/// <summary>Сколько журнала хоста хранить (ТЗ §37: bounded).</summary>
/// <param name="MaxFileBytes">Файл больше этого закрывается, запись продолжается в новом.</param>
/// <param name="MaxFiles">Сколько последних файлов хранить; старые удаляются.</param>
internal sealed record HostLogLimits(long MaxFileBytes, int MaxFiles)
{
    /// <summary>Не больше 5 МБ на диске: пять файлов по мегабайту.</summary>
    public static HostLogLimits Default { get; } = new(1024 * 1024, 5);
}

/// <summary>
/// Журнал хоста (#52): почему голубь пропал, что случилось с хранилищем. Пишется в каталог
/// данных приложения, каждая строка сразу на диск — запись переживает аварию процесса. Без
/// заголовков окон, путей и имён приложений (ТЗ §14): сообщения и исключения проходят через
/// <see cref="LogRedaction"/>.
/// </summary>
/// <remarks>
/// Журнал никогда не бросает: если писать некуда, голубь живёт без журнала. Методы можно
/// вызывать из любого потока — фоновая запись питомца сообщает об ошибках из своего.
/// </remarks>
internal sealed class HostLog : IDisposable
{
    private const string Prefix = "pigeon-";
    private const string Extension = ".log";

    private readonly string _directory;
    private readonly HostLogLimits _limits;
    private readonly Func<DateTimeOffset> _now;
    private readonly Lock _lock = new();
    private StreamWriter? _writer;
    private bool _broken;

    /// <summary>Сколько имён журнала перешагнуть, прежде признать каталог недоступным.</summary>
    private const int MaxNameAttempts = 16;

    public HostLog(string directory, HostLogLimits? limits = null, Func<DateTimeOffset>? now = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);

        _directory = directory;
        _limits = limits ?? HostLogLimits.Default;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        ArgumentOutOfRangeException.ThrowIfLessThan(_limits.MaxFileBytes, 1024);
        ArgumentOutOfRangeException.ThrowIfLessThan(_limits.MaxFiles, 1);
    }

    /// <summary>Файлы журнала от старого к новому (только собственные имена с номером и датой UTC).</summary>
    public IReadOnlyList<string> ListFiles()
    {
        try
        {
            if (!Directory.Exists(_directory))
            {
                return [];
            }

            List<(long Sequence, string Name, string Path)> matched = [];
            foreach (var path in Directory.GetFiles(_directory, Prefix + "*" + Extension))
            {
                var name = Path.GetFileName(path);
                if (TryParseLogFileName(name, out var sequence, out _))
                {
                    matched.Add((sequence, name, path));
                }
            }

            matched.Sort(static (a, b) =>
            {
                var bySequence = a.Sequence.CompareTo(b.Sequence);
                return bySequence != 0 ? bySequence : StringComparer.Ordinal.Compare(a.Name, b.Name);
            });
            return [.. matched.Select(static item => item.Path)];
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }

    internal static bool TryParseLogFileName(string fileName, out long sequence, out DateTimeOffset timestamp)
    {
        sequence = 0;
        timestamp = default;

        const int minSequenceDigits = 6;
        const int stampLength = 15; // yyyyMMdd-HHmmss
        const int minBodyLength = minSequenceDigits + 1 + stampLength;

        if (!fileName.StartsWith(Prefix, StringComparison.Ordinal) || !fileName.EndsWith(Extension, StringComparison.Ordinal))
        {
            return false;
        }

        var body = fileName.AsSpan(Prefix.Length, fileName.Length - Prefix.Length - Extension.Length);
        if (body.Length < minBodyLength || body[body.Length - stampLength - 1] != '-')
        {
            return false;
        }

        var seqSpan = body[..(body.Length - stampLength - 1)];
        var stampSpan = body[(body.Length - stampLength)..];

        if (seqSpan.Length < minSequenceDigits || (seqSpan.Length > minSequenceDigits && seqSpan[0] == '0') || !AreAsciiDigits(seqSpan))
        {
            return false;
        }

        if (!long.TryParse(seqSpan, NumberStyles.None, CultureInfo.InvariantCulture, out sequence) || sequence < 1)
        {
            sequence = 0;
            return false;
        }

        if (stampSpan[8] != '-' || !AreAsciiDigits(stampSpan[..8]) || !AreAsciiDigits(stampSpan[9..]))
        {
            sequence = 0;
            return false;
        }

        if (!DateTime.TryParseExact(
            stampSpan,
            "yyyyMMdd-HHmmss",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed))
        {
            sequence = 0;
            return false;
        }

        timestamp = new DateTimeOffset(DateTime.SpecifyKind(parsed, DateTimeKind.Utc));
        return true;
    }

    private static bool AreAsciiDigits(ReadOnlySpan<char> chars)
    {
        foreach (var ch in chars)
        {
            if (ch is < '0' or > '9')
            {
                return false;
            }
        }

        return chars.Length > 0;
    }

    public void Info(string message) => Write("INFO", message, null);

    public void Warn(string message, Exception? error = null) => Write("WARN", message, error);

    public void Error(string message, Exception? error = null) => Write("ERROR", message, error);

    public void Dispose()
    {
        lock (_lock)
        {
            // Через Break: закрытие файла может бросить (файл держит другой процесс), Dispose не бросает.
            Break();
        }
    }

    private void Write(string level, string message, Exception? error)
    {
        // Форматирование строки — тоже часть журнала: Scrub и Describe ходят по регуляркам с
        // таймаутом, и RegexMatchTimeoutException отлетал наружу из Info/Warn/Error (#122).
        // Несобранную строку теряем, а журнал оставляем живым.
        string line;
        DateTimeOffset now;
        try
        {
            now = _now().ToUniversalTime();
            var text = new StringBuilder()
                .Append(now.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture))
                .Append(' ').Append(level).Append(' ')
                .Append(LogRedaction.Scrub(message));
            if (error is not null)
            {
                text.AppendLine().Append(LogRedaction.Describe(error));
            }

            line = text.ToString();
        }
#pragma warning disable CA1031 // Журнал не вправе ронять то, что логируют (#122).
        catch (Exception failure) when (FaultBoundary.Recoverable(failure))
#pragma warning restore CA1031
        {
            return;
        }

        lock (_lock)
        {
            if (_broken)
            {
                return;
            }

            try
            {
                WriterFor(now).WriteLine(line);
            }
#pragma warning disable CA1031 // Писать некуда — голубь живёт без журнала, но не падает (#122).
            catch (Exception failure) when (FaultBoundary.Recoverable(failure))
#pragma warning restore CA1031
            {
                Break();
            }
        }
    }

    /// <summary>Текущий файл; если он перерос предел — новый, а лишние старые удаляются.</summary>
    private StreamWriter WriterFor(DateTimeOffset now)
    {
        if (_writer is { } current && current.BaseStream.Length < _limits.MaxFileBytes)
        {
            return current;
        }

        _writer?.Dispose();
        _writer = null;

        Directory.CreateDirectory(_directory);

        // Имя — сквозной номер и время UTC: номер продолжает самый новый файл, поэтому порядок имён
        // хронологический, даже если часы сдвинулись назад, а имя удалённого файла не переиспользуется.
        var stamp = now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var sequence = NextSequence();
        for (var attempt = 0; attempt < MaxNameAttempts; attempt++, sequence++)
        {
            var path = Path.Combine(_directory, $"{Prefix}{sequence:D6}-{stamp}{Extension}");
            try
            {
                // CreateNew вместо «проверить File.Exists и создать»: между проверкой и созданием имя
                // успевает занять другой процесс (часы в имени — с шагом в секунду), и IOException от
                // этого выключал журнал навсегда. Занято или недоступно — пробуем следующее имя (#122).
                var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };
                RemoveOld();
                return _writer;
            }
            catch (IOException) when (attempt + 1 < MaxNameAttempts)
            {
            }
            catch (UnauthorizedAccessException) when (attempt + 1 < MaxNameAttempts)
            {
            }
        }

        throw new IOException($"Не удалось создать файл журнала: {MaxNameAttempts} имён подряд недоступны.");
    }

    private long NextSequence()
    {
        var files = ListFiles();
        if (files.Count == 0)
        {
            return 1;
        }

        return TryParseLogFileName(Path.GetFileName(files[^1]), out var last, out _)
            ? last + 1
            : files.Count + 1;
    }

    private void RemoveOld()
    {
        var files = ListFiles();
        for (var i = 0; i < files.Count - _limits.MaxFiles; i++)
        {
            try
            {
                File.Delete(files[i]);
            }
            catch (IOException)
            {
                // Файл держит кто-то ещё — удалится при следующей смене файла.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private void Break()
    {
        _broken = true;
        try
        {
            _writer?.Dispose();
        }
#pragma warning disable CA1031 // Закрыть файл не удалось — журнал уже сломан, голубя не роняем (#122).
        catch (Exception failure) when (FaultBoundary.Recoverable(failure))
#pragma warning restore CA1031
        {
        }

        _writer = null;
    }
}

/// <summary>
/// Что можно писать в журнал хоста (ТЗ §14): пути к файлам заменяются заглушкой — в них имя
/// пользователя, — стек исключения пишется без файлов и номеров строк.
/// </summary>
internal static partial class LogRedaction
{
    public const string PathMark = "<путь>";
    public const string UserMark = "<пользователь>";

    private static readonly Lock RootsLock = new();
    private static string[] _roots = KnownRoots();

    /// <summary>
    /// Сообщение без путей и имени пользователя. Путь вычищается целиком, со всеми сегментами после
    /// корня — в именах файлов и каталогов бывают имена людей и проектов. Сегмент тянется до
    /// разделителя, кавычки, двоеточия или конца строки и может содержать пробелы, поэтому иногда
    /// вместе с путём уходит и конец сообщения: лучше потерять пару слов, чем имя файла.
    /// Сначала — известные корни (профиль, AppData, временный каталог, каталоги из
    /// <see cref="Protect"/>), затем всё, что похоже на путь Windows (<c>C:\…</c>, <c>\\сервер\…</c>)
    /// или Unix (<c>/home/…</c>, <c>/Users/…</c>), затем имя пользователя отдельным словом.
    /// </summary>
    public static string Scrub(string? text) => Scrub(text, Volatile.Read(ref _roots), Environment.UserName);

    /// <summary>Каталог, путь к которому не должен попасть в журнал: данные приложения, листы спрайтов.</summary>
    public static void Protect(string? path)
    {
        if (Normalize(path) is not { } root)
        {
            return;
        }

        lock (RootsLock)
        {
            _roots = [.. _roots.Append(root).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(r => r.Length)];
        }
    }

    internal static string Scrub(string? text, IReadOnlyList<string> roots, string? userName)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        foreach (var root in roots)
        {
            // Корень — только целым сегментом: «C:\Users\Ivan» не совпадает с началом «C:\Users\Ivanov».
            text = Regex.Replace(
                text,
                Regex.Escape(root) + @"(?![^\\/\s""'<>|*?:])" + Segments,
                PathMark,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(1));
        }

        text = Paths().Replace(text, PathMark);

        // Короткое имя совпало бы с обычными словами; имя из профиля уже заменено вместе с путём.
        if (userName is { Length: >= 3 })
        {
            text = Regex.Replace(text, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(userName)}(?![\p{{L}}\p{{N}}])", UserMark, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }

        return text;
    }

    private static string[] KnownRoots() =>
    [
        .. new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Path.GetTempPath(),
        }
        .Select(Normalize)
        .OfType<string>()
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderByDescending(r => r.Length),
    ];

    /// <summary>Полный путь без завершающего разделителя; корень диска и пустое — не защищаются.</summary>
    private static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return full.Length > 3 ? full : null;
    }

    /// <summary>Тип, сообщение и стек исключения и всех вложенных.</summary>
    public static string Describe(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);

        var text = new StringBuilder();
        Append(text, error, depth: 0);
        return text.ToString().TrimEnd();
    }

    private static void Append(StringBuilder text, Exception error, int depth)
    {
        var indent = new string(' ', depth * 2);
        text.Append(indent).Append(error.GetType().FullName).Append(": ").AppendLine(Scrub(error.Message));

        // Без файлов: в путях исходников и сборок — каталоги машины, на которой собрано.
        var frames = new StackTrace(error, fNeedFileInfo: false).ToString();
        foreach (var line in frames.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            text.Append(indent).Append("  ").AppendLine(Scrub(line));
        }

        if (depth >= 4)
        {
            return;
        }

        var inner = error is AggregateException aggregate ? aggregate.InnerExceptions : (IEnumerable<Exception>)(error.InnerException is { } one ? [one] : []);
        foreach (var nested in inner)
        {
            text.Append(indent).AppendLine("  ---> ");
            Append(text, nested, depth + 1);
        }
    }

    /// <summary>
    /// Символ имени в пути. Двоеточие — тоже, кроме «путь: сообщение» (за ним пробел или конец
    /// строки): в путях Unix оно допустимо, а в <c>\\?\C:\…</c> стоит посреди пути. Апостроф —
    /// только между буквами или цифрами (<c>O'Connor</c>, <c>Bob's Projects</c>): раньше он вовсе
    /// не входил в имя, и из «D:\O'Connor\Private\pigeon.db» оставался хвост пути; теперь
    /// закрывающая кавычка вокруг пути всё так же остаётся на месте (#122).
    /// </summary>
    private const string NameChar = @"(?:[^\\/""'<>|*?\r\n:]|:(?!\s|$)|(?<=[\p{L}\p{N}])'(?=[\p{L}\p{N}]))";

    /// <summary>Имя сервера или шары в UNC: без разделителей, пробелов и масок.</summary>
    private const string ShareName = @"(?:[^\\/\s""'<>|*?\r\n:]|:(?!\s|$))+";

    /// <summary>Сегменты пути после корня: разделитель и символы имени до следующего разделителя.</summary>
    private const string Segments = @"(?:[\\/]" + NameChar + "*)*";

    /// <summary>
    /// Пути, которые нельзя показывать в журнале: диск Windows, UNC (оба написания) и известные
    /// каталоги Unix. «//…» — то же, что «\\…»: приложение получает путь в том написании, в каком
    /// его собрал вызывающий код. Прямые слэши без имени сервера («a//b», URL после «:») не трогаем.
    /// </summary>
    [GeneratedRegex(
        @"(?<![\p{L}\p{N}])[A-Za-z]:[\\/]" + NameChar + "*" + Segments +
        @"|\\\\(?:[?.][\\/])?" + ShareName + Segments +
        @"|(?:(?<![\p{L}\p{N}:/])|(?<=file:))//" + ShareName + @"[\\/]" + NameChar + "*" + Segments +
        @"|(?<![\p{L}\p{N}])/(?:home|Users|root|tmp|var|private|mnt|media)(?![^/\s""'<>|*?:])" + Segments,
        RegexOptions.CultureInvariant)]
    private static partial Regex Paths();
}
