using Microsoft.Data.Sqlite;
using Pigeon.Simulation;

namespace Pigeon.Persistence.Tests;

/// <summary>Временный каталог с базой; удаляется после теста.</summary>
internal sealed class TestDatabase : IDisposable
{
    private const int PageSize = 4096;

    public TestDatabase()
    {
        Directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pigeon-tests", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(Directory);
        Path = System.IO.Path.Combine(Directory, "pigeon.db");
    }

    public string Directory { get; }

    public string Path { get; }

    public static PigeonSimulation RunSimulation(ulong seed, int ticks)
    {
        var simulation = new PigeonSimulation(seed, SimulationOptions.Desktop);
        for (var i = 0; i < ticks; i++)
        {
            if ((simulation.Tick + 1) % 333 == 0)
            {
                simulation.Submit(new UserPoked());
            }

            simulation.RunTicks(1);
        }

        return simulation;
    }

    public static string Query(string databasePath, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false,
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }

    /// <summary>
    /// Выполняет SQL над готовым файлом, не меняя его журнал: соединение без прагм, поэтому
    /// резервная копия остаётся самостоятельным файлом в режиме DELETE, как её делает ротатор.
    /// </summary>
    public static void Execute(string databasePath, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false,
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>Создаёт базу из SQL-фикстуры в каталоге <c>Fixtures</c>.</summary>
    public static void CreateFromFixture(string databasePath, string fixture)
    {
        var sql = File.ReadAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture));
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false,
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Портит все страницы после первой: заголовок базы (<c>sqlite_master</c>) остаётся целым,
    /// данные — мусор. Так видно, что открытие проверяет не только первые 100 байт (#110).
    /// </summary>
    public static void DamageDataPages(string databasePath)
    {
        using (var file = new FileStream(databasePath, FileMode.Open, FileAccess.ReadWrite))
        {
            if (file.Length <= PageSize)
            {
                throw new InvalidOperationException("В базе нет страниц данных, портить нечего: проверка потеряла бы смысл.");
            }

            var garbage = new byte[PageSize];
            Array.Fill(garbage, byte.MaxValue);
            file.Seek(PageSize, SeekOrigin.Begin);
            while (file.Position < file.Length)
            {
                file.Write(garbage, 0, (int)Math.Min(garbage.Length, file.Length - file.Position));
            }
        }

        // В нечекпоинченном WAL могут лежать целые страницы — убираем спутниковые файлы,
        // чтобы испорченные страницы основной базы были действительно видны (#110, ревью).
        File.Delete(databasePath + "-wal");
        File.Delete(databasePath + "-shm");
    }

    public void Dispose()
    {
        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (IOException)
        {
            // Временный каталог; если файл ещё занят, его уберёт система.
        }
    }
}
