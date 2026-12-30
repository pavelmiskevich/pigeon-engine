using Pigeon.Simulation.Persistence;

namespace Pigeon.Persistence.Sqlite;

/// <summary>
/// Миграции схемы SQLite (ADR-0017). Версия хранится в <c>PRAGMA user_version</c>, каждая
/// миграция выполняется вместе с повышением версии в одной транзакции.
/// </summary>
public sealed class SqliteSchemaMigrator : ISchemaMigrator
{
    /// <summary>
    /// Структура схемы по версиям: таблицы и их столбцы, которые дают миграции до этой версии.
    /// Нужна проверке резервных копий: <c>PRAGMA quick_check</c> проходит и у базы с целым
    /// заголовком, но без таблиц, поэтому пригодность решает структура, а не только версия (#95).
    /// Каждое новое поколение миграций обязано добавить сюда свою запись — иначе копии с ним
    /// не пройдут проверку пригодности, а тест структуры в SchemaMigratorTests это заметит.
    /// </summary>
    public static readonly IReadOnlyDictionary<int, IReadOnlyDictionary<string, IReadOnlySet<string>>> ExpectedColumns =
        BuildExpectedColumns();

    /// <summary>Миграции по порядку: индекс + 1 = версия схемы после миграции.</summary>
    internal static IReadOnlyList<string> Migrations { get; } =
    [
        // v1: снимки и журнал входов.
        """
        CREATE TABLE snapshots (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            pet_id TEXT NOT NULL,
            tick INTEGER NOT NULL,
            format_version INTEGER NOT NULL,
            payload TEXT NOT NULL
        );
        CREATE TABLE journal (
            pet_id TEXT NOT NULL,
            position INTEGER NOT NULL,
            tick INTEGER NOT NULL,
            type TEXT NOT NULL,
            PRIMARY KEY (pet_id, position)
        ) WITHOUT ROWID;
        """,

        // v2: позиция журнала у снимка — чтобы находить хвост журнала без разбора JSON.
        // Для существующих строк значение переносится из payload.
        """
        ALTER TABLE snapshots ADD COLUMN journal_length INTEGER NOT NULL DEFAULT 0;
        UPDATE snapshots SET journal_length = COALESCE(json_extract(payload, '$.journalLength'), 0);
        CREATE INDEX ix_snapshots_pet ON snapshots (pet_id, id);
        """,

        // v3: данные входа — длительность отсутствия, позже решения провайдеров (ADR-0016).
        // У старых входов данных нет, поэтому колонка допускает NULL.
        """
        ALTER TABLE journal ADD COLUMN payload TEXT NULL;
        """,

        // v4: питомец в продукте (#33) — неизменная часть (ТЗ §5.1) и настенное время сохранения
        // снимка: по нему хост считает время отсутствия (ТЗ §6.3). У старых снимков времени нет.
        """
        CREATE TABLE pets (
            id TEXT NOT NULL PRIMARY KEY,
            name TEXT NOT NULL,
            born_at TEXT NOT NULL,
            seed INTEGER NOT NULL,
            plumage INTEGER NOT NULL,
            schema_version INTEGER NOT NULL
        ) WITHOUT ROWID;
        ALTER TABLE snapshots ADD COLUMN saved_at TEXT NULL;
        """,
    ];

    private readonly string _databasePath;

    public SqliteSchemaMigrator(string databasePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(databasePath);
        _databasePath = databasePath;
    }

    public static int LatestVersion => Migrations.Count;

    public int CurrentVersion => LatestVersion;

    public ValueTask<int> GetVersionAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!File.Exists(_databasePath))
        {
            return ValueTask.FromResult(0);
        }

        using var connection = SqliteConnections.OpenReadOnly(_databasePath);
        SqliteConnections.Execute(connection, "PRAGMA busy_timeout = 5000;");
        return ValueTask.FromResult(SqliteConnections.Scalar<int>(connection, "PRAGMA user_version;"));
    }

    public ValueTask MigrateAsync(CancellationToken cancellationToken)
    {
        using var connection = SqliteConnections.Open(_databasePath);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Версия читается внутри write-транзакции (BEGIN IMMEDIATE): другой процесс, открывший
            // ту же базу одновременно, не применит ту же миграцию второй раз (#61).
            using var transaction = connection.BeginTransaction(deferred: false);
            var version = SqliteConnections.Scalar<int>(connection, "PRAGMA user_version;", transaction);
            if (version < 0)
            {
                throw new InvalidDataException($"Некорректная версия схемы базы данных: {version}.");
            }

            if (version > LatestVersion)
            {
                throw new NotSupportedException(
                    $"База создана более новой версией приложения (схема {version}, поддерживается до {LatestVersion}).");
            }

            if (version == LatestVersion)
            {
                transaction.Commit();
                return ValueTask.CompletedTask;
            }

            SqliteConnections.Execute(connection, Migrations[version], transaction);
            SqliteConnections.Execute(connection, $"PRAGMA user_version = {version + 1};", transaction);
            transaction.Commit();
        }
    }

    /// <summary>Структура по версиям: каждое поколение строится из предыдущего добавлением тех же столбцов, что в миграции.</summary>
    private static IReadOnlyDictionary<int, IReadOnlyDictionary<string, IReadOnlySet<string>>> BuildExpectedColumns()
    {
        var v1 = new Dictionary<string, IReadOnlySet<string>>
        {
            ["snapshots"] = ColumnsOf("id", "pet_id", "tick", "format_version", "payload"),
            ["journal"] = ColumnsOf("pet_id", "position", "tick", "type"),
        };
        var v2 = ExtendedWith(v1, ("snapshots", ["journal_length"]));
        var v3 = ExtendedWith(v2, ("journal", ["payload"]));
        var v4 = ExtendedWith(v3, ("pets", ["id", "name", "born_at", "seed", "plumage", "schema_version"]), ("snapshots", ["saved_at"]));

        return new Dictionary<int, IReadOnlyDictionary<string, IReadOnlySet<string>>>
        {
            [1] = v1,
            [2] = v2,
            [3] = v3,
            [4] = v4,
        };
    }

    private static IReadOnlySet<string> ColumnsOf(params string[] names) => new HashSet<string>(names, StringComparer.Ordinal);

    private static IReadOnlyDictionary<string, IReadOnlySet<string>> ExtendedWith(
        IReadOnlyDictionary<string, IReadOnlySet<string>> from,
        params (string Table, string[] Added)[] additions)
    {
        var result = from.ToDictionary(entry => entry.Key, entry => (IReadOnlySet<string>)new HashSet<string>(entry.Value, StringComparer.Ordinal));
        foreach (var (table, added) in additions)
        {
            if (!result.TryGetValue(table, out var existing))
            {
                result[table] = ColumnsOf(added);
                continue;
            }

            var merged = new HashSet<string>(existing, StringComparer.Ordinal);
            foreach (var name in added)
            {
                merged.Add(name);
            }

            result[table] = merged;
        }

        return result;
    }
}
