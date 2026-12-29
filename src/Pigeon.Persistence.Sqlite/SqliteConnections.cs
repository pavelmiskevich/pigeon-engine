using Microsoft.Data.Sqlite;

namespace Pigeon.Persistence.Sqlite;

/// <summary>Открытие соединений с едиными настройками надёжности.</summary>
internal static class SqliteConnections
{
    public static SqliteConnection Open(string databasePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(databasePath);

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            // Без пула: файл не остаётся открытым после Dispose, его можно копировать и удалять.
            Pooling = false,
        }.ToString();

        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();

            // Ожидание блокировки — первым: переход в WAL сам требует блокировки файла (#60).
            // WAL переживает аварийное завершение процесса без порчи файла; FULL — подтверждённая
            // транзакция не теряется и при отключении питания. Пишем редко, цена не важна.
            Execute(connection, "PRAGMA busy_timeout = 5000;");
            Execute(connection, "PRAGMA journal_mode = WAL;");
            Execute(connection, "PRAGMA synchronous = FULL;");
            return connection;
        }
        catch
        {
            // Иначе файл базы остаётся открытым процессом: его не скопировать и не заменить (#60).
            connection.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Соединение только для чтения: файл нельзя ни испортить проверкой, ни создать заново на его
    /// месте. Им проверяют резервные копии, которые должны оставаться самостоятельными файлами.
    /// </summary>
    public static SqliteConnection OpenReadOnly(string databasePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(databasePath);

        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public static void Execute(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        command.ExecuteNonQuery();
    }

    /// <summary>Первый столбец всего результата как список строк: схема читается целиком, читатель не висит.</summary>
    public static List<string> Strings(SqliteConnection connection, string sql, string? parameterName = null, string? parameterValue = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        if (parameterName is not null)
        {
            command.Parameters.AddWithValue(parameterName, parameterValue);
        }

        using var reader = command.ExecuteReader();
        var values = new List<string>();
        while (reader.Read())
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }

    public static T Scalar<T>(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        return (T)Convert.ChangeType(command.ExecuteScalar()!, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
    }
}
