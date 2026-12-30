using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Pigeon.Persistence.Sqlite;

/// <summary>
/// Ежедневные резервные копии базы через SQLite backup API (ТЗ §31): копия согласована даже
/// во время записи. Хранятся последние <see cref="Keep"/> копий.
/// </summary>
/// <remarks>
/// Копируется только существующая база питомца со схемой: иначе ротация вытеснила бы настоящие
/// копии пустыми (#59). Старые копии удаляются только после того, как новая создана и проверена.
/// </remarks>
public sealed class SqliteBackupRotator
{
    public const int DefaultKeep = 7;

    private const string FilePrefix = "pigeon-";
    private const string FileExtension = ".db";
    private const string TimestampFormat = "yyyyMMdd-HHmmss";

    private readonly string _databasePath;
    private readonly string _backupDirectory;

    public SqliteBackupRotator(string databasePath, string backupDirectory, int keep = DefaultKeep)
    {
        ArgumentException.ThrowIfNullOrEmpty(databasePath);
        ArgumentException.ThrowIfNullOrEmpty(backupDirectory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(keep);

        _databasePath = databasePath;
        _backupDirectory = backupDirectory;
        Keep = keep;
    }

    public int Keep { get; }

    /// <summary>Копии от новой к старой. Имя содержит время UTC, поэтому порядок имён — хронологический.</summary>
    public IReadOnlyList<string> ListBackups() =>
        Directory.Exists(_backupDirectory)
            ? [.. Directory.EnumerateFiles(_backupDirectory, FilePrefix + "*" + FileExtension)
                .Where(f => TryParseTimestamp(f, out _))
                .OrderDescending(StringComparer.Ordinal)]
            : [];

    /// <summary>Делает копию, если за текущие сутки (UTC) её ещё нет. Возвращает путь новой копии.</summary>
    public string? BackupIfDue(DateTimeOffset now)
    {
        var today = now.UtcDateTime.Date;
        foreach (var existing in ListBackups())
        {
            if (TryParseTimestamp(existing, out var existingTime) && existingTime.Date == today)
            {
                return null;
            }
        }

        return CreateBackup(now);
    }

    /// <exception cref="IOException">Базы нет, она пустая, повреждена или копия не прошла проверку.</exception>
    public string CreateBackup(DateTimeOffset now)
    {
        if (!File.Exists(_databasePath))
        {
            throw new FileNotFoundException("Базы питомца нет — копировать нечего.", _databasePath);
        }

        Directory.CreateDirectory(_backupDirectory);
        RemoveLeftovers();
        var name = FilePrefix + now.UtcDateTime.ToString(TimestampFormat, CultureInfo.InvariantCulture) + FileExtension;
        var path = Path.Combine(_backupDirectory, name);
        var temporary = path + ".tmp";

        try
        {
            // Источник — только для чтения: так SQLite не создаст пустую базу на месте пропавшей.
            using (var source = OpenReadOnly(_databasePath))
            {
                var schema = SqliteConnections.Scalar<int>(source, "PRAGMA user_version;");
                if (schema == 0)
                {
                    throw new IOException($"«{_databasePath}» — не база питомца: схемы нет.");
                }

                using var destination = SqliteConnections.Open(temporary);
                source.BackupDatabase(destination);
                // Копия — самостоятельный файл, без WAL рядом.
                SqliteConnections.Execute(destination, "PRAGMA journal_mode = DELETE;");
                if (SqliteConnections.Scalar<int>(destination, "PRAGMA user_version;") != schema)
                {
                    throw new IOException($"Копия «{temporary}» не совпала с базой по версии схемы.");
                }

                // Копия повторяет страницы как есть, поэтому битая база стала бы свежей копией и
                // вытеснила бы исправные: проверяем цель до того, как копия зачтена (#110).
                var verdict = StoreIntegrity.Verdict(destination);
                if (!string.Equals(verdict, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException($"«{_databasePath}» не прошла проверку целостности — копия не создана: {verdict}");
                }
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            DeleteWithSidecars(temporary);
        }

        Prune(path);
        return path;
    }

    private static SqliteConnection OpenReadOnly(string databasePath)
    {
        SqliteConnection? connection = null;
        try
        {
            connection = SqliteConnections.OpenReadOnly(databasePath);
            SqliteConnections.Execute(connection, "PRAGMA busy_timeout = 5000;");
            return connection;
        }
        catch (SqliteException e)
        {
            connection?.Dispose();
            throw new IOException($"Базу «{databasePath}» не открыть для копирования: {e.Message}", e);
        }
    }

    /// <summary>Временные файлы прошлых копий, оборванных аварией (включая WAL-спутники).</summary>
    private void RemoveLeftovers()
    {
        foreach (var leftover in Directory.EnumerateFiles(_backupDirectory, FilePrefix + "*" + FileExtension + ".tmp*"))
        {
            if (leftover.EndsWith(".tmp", StringComparison.Ordinal)
                || leftover.EndsWith(".tmp-wal", StringComparison.Ordinal)
                || leftover.EndsWith(".tmp-shm", StringComparison.Ordinal)
                || leftover.EndsWith(".tmp-journal", StringComparison.Ordinal))
            {
                TryDelete(leftover);
            }
        }
    }

    private void Prune(string protectedPath)
    {
        var protectedName = Path.GetFileName(protectedPath);
        var keptOthers = 0;
        foreach (var candidate in ListBackups())
        {
            if (string.Equals(Path.GetFileName(candidate), protectedName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (keptOthers < Keep - 1)
            {
                keptOthers++;
                continue;
            }

            TryDelete(candidate);
        }
    }

    private static void DeleteWithSidecars(string path)
    {
        foreach (var suffix in SqlitePetStore.Sidecars.Prepend(string.Empty))
        {
            TryDelete(path + suffix);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Ошибка очистки временного или старого файла не должна маскировать основную ошибку или ломать копирование (#121).
        }
    }

    private static bool TryParseTimestamp(string path, out DateTime timestamp)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        timestamp = default;
        return name.StartsWith(FilePrefix, StringComparison.Ordinal)
            && DateTime.TryParseExact(
                name[FilePrefix.Length..],
                TimestampFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out timestamp);
    }
}
