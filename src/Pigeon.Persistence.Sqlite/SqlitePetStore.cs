using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Pigeon.Core;
using Pigeon.Persistence.Sqlite.Serialization;
using Pigeon.Simulation;
using Pigeon.Simulation.Persistence;

namespace Pigeon.Persistence.Sqlite;

/// <summary>
/// Снимки и журнал питомца в SQLite (ADR-0017). Каждый метод открывает своё соединение, поэтому
/// экземпляр можно использовать из любого потока; запись — из фонового (<see cref="BackgroundPetWriter"/>).
/// </summary>
public sealed class SqlitePetStore : IPetStore, IEventJournal
{
    /// <summary>Сколько последних снимков хранится на питомца.</summary>
    public const int SnapshotsToKeep = 10;

    /// <summary>
    /// Спутниковые файлы базы: набор один и для карантина, и для восстановления, чтобы ни один
    /// горячий журнал не пережил перенос файла (#111, #95).
    /// </summary>
    internal static readonly string[] Sidecars = ["-wal", "-shm", "-journal"];

    private readonly string _databasePath;
    private readonly TimeProvider _clock;

    private SqlitePetStore(string databasePath, StoreOpenReport report, TimeProvider clock)
    {
        _databasePath = databasePath;
        OpenReport = report;
        _clock = clock;
    }

    /// <summary>Открывает базу, при необходимости создаёт её и применяет миграции.</summary>
    public static ValueTask<SqlitePetStore> OpenAsync(string databasePath, CancellationToken cancellationToken = default) =>
        OpenAsync(databasePath, StoreOpenOptions.Default, cancellationToken);

    /// <summary>
    /// Открывает базу, при необходимости создаёт её и применяет миграции (#17). Временные ошибки
    /// (<c>SQLITE_IOERR</c>, <c>SQLITE_BUSY</c> — например, сразу после аварии, пока система
    /// освобождает файлы) повторяются с растущей паузой. Испорченная база восстанавливается из
    /// резервной копии, если каталог копий задан: пригодные перебираются от новой к старой,
    /// проверяются и мигрируются в копии рядом с базой, и лишь тогда оригинал откладывается
    /// рядом, а копия занимает её место (#95). Пригодной копии нет —
    /// <see cref="PetStoreCorruptedException"/>, исходные файлы остаются на месте.
    /// Целостность проверяется <c>PRAGMA quick_check(1)</c>, поэтому порча любой страницы,
    /// а не только заголовка, запускает восстановление (#110).
    /// </summary>
    public static ValueTask<SqlitePetStore> OpenAsync(string databasePath, StoreOpenOptions options, CancellationToken cancellationToken = default) =>
        OpenAsync(databasePath, options, Task.Delay, cancellationToken);

    internal static async ValueTask<SqlitePetStore> OpenAsync(
        string databasePath,
        StoreOpenOptions options,
        Func<TimeSpan, CancellationToken, Task> delay,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(databasePath);
        ArgumentNullException.ThrowIfNull(options);

        var migrator = new SqliteSchemaMigrator(databasePath);
        async ValueTask<bool> Migrate()
        {
            await migrator.MigrateAsync(cancellationToken).ConfigureAwait(false);
            // Миграция читает только заголовок страницы 1: битые страницы данных видны лишь
            // quick_check, и иначе открытие возвращается успешно, а падает уже загрузка питомца (#110).
            StoreIntegrity.EnsureIntact(databasePath);
            return true;
        }

        try
        {
            var (_, attempts, errors) = await TransientRetry.RunAsync(Migrate, options.RetryBudget, delay, cancellationToken).ConfigureAwait(false);
            return new SqlitePetStore(databasePath, new StoreOpenReport(attempts, errors), options.Clock ?? TimeProvider.System);
        }
        catch (SqliteException corruption) when (TransientRetry.IsCorruption(corruption))
        {
            var candidates = options.BackupDirectory is { } directory
                ? new SqliteBackupRotator(databasePath, directory).ListBackups()
                : [];
            // Отказ кандидата (любая ошибка, кроме временной ошибки SQLite и отмены) снимает копию
            // с рассмотрения: перебор идёт дальше — к копиям старше (#95, ревью).
            Exception? rejected = null;

            // Копии перебираются от новой к старой, и на место базы встаёт первая пригодная: свежая
            // копия может быть с битым заголовком или нулевой длины, а SQLite принимает пустой файл
            // как новую базу — питомец начал бы жизнь заново и потерял бы снимок (#95).
            foreach (var candidate in candidates.Where(IsUsableBackup))
            {
                // Кандидат проверяется и мигрируется в копии рядом с базой: битая копия не должна
                // касаться ни рабочего пути, ни карантина — иначе уже неудачная попытка оставила
                // бы на месте базы битый файл, а оригинал уехал в карантин впустую (#95, ревью).
                var staging = databasePath + ".restore";
                try
                {
                    File.Copy(candidate, staging, overwrite: true);
                    ClearSidecars(staging);
                    var stagingMigrator = new SqliteSchemaMigrator(staging);
                    async ValueTask<bool> MigrateCandidate()
                    {
                        await stagingMigrator.MigrateAsync(cancellationToken).ConfigureAwait(false);
                        StoreIntegrity.EnsureIntact(staging);
                        return true;
                    }

                    var (_, attempts, errors) = await TransientRetry.RunAsync(MigrateCandidate, options.RetryBudget, delay, cancellationToken).ConfigureAwait(false);

                    // Готовый кандидат обязан иметь структуру своей версии: quick_check проходит и у
                    // файла с целым заголовком, но без таблиц, и хранилище встало бы на копию, где
                    // нечего читать, — копия отклоняется до карантина оригинала (#95, ревью).
                    if (!HasExpectedSchema(staging, out var structureProblem))
                    {
                        throw new InvalidDataException($"резервная копия «{candidate}»: {structureProblem}.");
                    }

                    // Только теперь, когда исправная копия готова, оригинал уезжает в карантин,
                    // а кандидат занимает его место вместе со своими журналами.
                    var quarantine = Quarantine(databasePath, options.Clock ?? TimeProvider.System);
                    ClearSidecars(databasePath);
                    File.Move(staging, databasePath, overwrite: true);
                    foreach (var sidecar in Sidecars)
                    {
                        if (File.Exists(staging + sidecar))
                        {
                            File.Move(staging + sidecar, databasePath + sidecar, overwrite: true);
                        }
                    }

                    return new SqlitePetStore(databasePath, new StoreOpenReport(attempts, errors, candidate, quarantine), options.Clock ?? TimeProvider.System);
                }
                catch (Exception rejection) when (IsCandidateRejection(rejection))
                {
                    // Копия не годится (бита, чужая, не мигрируется или не хранит нужную структуру) —
                    // пробуем следующую, старше; временные ошибки и отмена сюда не попадают (#95, ревью).
                    rejected = rejection;
                }
                finally
                {
                    File.Delete(staging);
                    ClearSidecars(staging);
                }
            }

            // Пригодной копии нет: ничего не меняем — испорченная база и все файлы копий остаются
            // на местах, доступные для ручного восстановления. Причина отказа последней копии —
            // в сообщении: по ней хост и человек поймут, чем копия не устроила (#95, ревью).
            throw new PetStoreCorruptedException(
                $"База питомца «{databasePath}» испорчена (код SQLite {corruption.SqliteExtendedErrorCode}), пригодной резервной копии нет" +
                (rejected is null ? "." : $"; последняя отклонена: {rejected.Message}"),
                rejected ?? corruption);
        }
    }

    public string DatabasePath => _databasePath;

    /// <summary>Как прошло открытие: повторы и восстановление из копии — для журнала хоста.</summary>
    public StoreOpenReport OpenReport { get; }

    /// <summary>Самый старый хранимый снимок: с него воспроизводится жизнь, когда журнал до него усечён.</summary>
    public ValueTask<SimulationSnapshot?> LoadOldestAsync(PetId petId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var connection = SqliteConnections.Open(_databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload FROM snapshots WHERE pet_id = $pet ORDER BY id LIMIT 1;";
        command.Parameters.AddWithValue("$pet", petId.ToString());

        var payload = command.ExecuteScalar() as string;
        return ValueTask.FromResult(payload is null ? null : SnapshotSerializer.Deserialize(payload));
    }

    /// <summary>
    /// Ограничивает журнал питомца на диске (ТЗ §31, §37; #17): удаляет снимки старше
    /// <see cref="JournalRetention.MaxAge"/> и самые старые снимки, пока журнал от самого старого
    /// оставшегося снимка больше <see cref="JournalRetention.MaxBytes"/>, а затем — записи журнала
    /// до этого снимка. Последний снимок остаётся всегда. Вызывать из фонового потока.
    /// </summary>
    public ValueTask<JournalTrimResult> TrimJournalAsync(PetId petId, JournalRetention retention, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(retention);
        cancellationToken.ThrowIfCancellationRequested();

        using var connection = SqliteConnections.Open(_databasePath);
        using var transaction = connection.BeginTransaction(deferred: false);
        var pet = petId.ToString();

        var snapshots = new List<(long Id, long Tick, long JournalLength)>();
        using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT id, tick, journal_length FROM snapshots WHERE pet_id = $pet ORDER BY id DESC;";
            select.Parameters.AddWithValue("$pet", pet);
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                snapshots.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2)));
            }
        }

        if (snapshots.Count == 0)
        {
            transaction.Commit();
            return ValueTask.FromResult(new JournalTrimResult(0, 0, null));
        }

        var latest = snapshots[0];
        var step = LoadLatestPayload(connection, transaction, pet).Options.Step;
        var maxAgeTicks = retention.MaxAge.Ticks / step.Ticks;
        var keep = snapshots.TakeWhile((s, i) => i == 0 || latest.Tick - s.Tick <= maxAgeTicks).Count();
        while (keep > 1 && JournalBytesFrom(connection, transaction, pet, snapshots[keep - 1].JournalLength) > retention.MaxBytes)
        {
            keep--;
        }

        var oldest = snapshots[keep - 1];
        using (var dropSnapshots = connection.CreateCommand())
        {
            dropSnapshots.Transaction = transaction;
            dropSnapshots.CommandText = "DELETE FROM snapshots WHERE pet_id = $pet AND id < $oldest;";
            dropSnapshots.Parameters.AddWithValue("$pet", pet);
            dropSnapshots.Parameters.AddWithValue("$oldest", oldest.Id);
            dropSnapshots.ExecuteNonQuery();
        }

        long entriesRemoved;
        using (var dropJournal = connection.CreateCommand())
        {
            dropJournal.Transaction = transaction;
            dropJournal.CommandText = "DELETE FROM journal WHERE pet_id = $pet AND position < $from;";
            dropJournal.Parameters.AddWithValue("$pet", pet);
            dropJournal.Parameters.AddWithValue("$from", oldest.JournalLength);
            entriesRemoved = dropJournal.ExecuteNonQuery();
        }

        transaction.Commit();
        return ValueTask.FromResult(new JournalTrimResult(snapshots.Count - keep, entriesRemoved, new ReplayStart(oldest.Tick, oldest.JournalLength)));
    }

    public ValueTask<SimulationSnapshot?> LoadLatestAsync(PetId petId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var connection = SqliteConnections.Open(_databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload FROM snapshots WHERE pet_id = $pet ORDER BY id DESC LIMIT 1;";
        command.Parameters.AddWithValue("$pet", petId.ToString());

        var payload = command.ExecuteScalar() as string;
        return ValueTask.FromResult(payload is null ? null : SnapshotSerializer.Deserialize(payload));
    }

    public ValueTask SaveAsync(
        PetId petId,
        SimulationSnapshot snapshot,
        IReadOnlyList<JournalEntry> newJournalEntries,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(newJournalEntries);
        cancellationToken.ThrowIfCancellationRequested();
        snapshot.Validate();

        var firstPosition = snapshot.JournalLength - newJournalEntries.Count;
        ArgumentOutOfRangeException.ThrowIfNegative(firstPosition, nameof(newJournalEntries));
        var payload = SnapshotSerializer.Serialize(snapshot);

        using var connection = SqliteConnections.Open(_databasePath);

        // BEGIN IMMEDIATE: блокировка записи берётся сразу, до чтения длины журнала (#61).
        using var transaction = connection.BeginTransaction(deferred: false);

        AppendJournal(connection, transaction, petId, firstPosition, newJournalEntries);

        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText =
                """
                INSERT INTO snapshots (pet_id, tick, format_version, journal_length, payload, saved_at)
                VALUES ($pet, $tick, $format, $journal, $payload, $saved);
                """;
            insert.Parameters.AddWithValue("$pet", petId.ToString());
            insert.Parameters.AddWithValue("$tick", snapshot.Tick);
            insert.Parameters.AddWithValue("$format", snapshot.FormatVersion);
            insert.Parameters.AddWithValue("$journal", snapshot.JournalLength);
            insert.Parameters.AddWithValue("$payload", payload);
            insert.Parameters.AddWithValue("$saved", FormatTime(_clock.GetUtcNow()));
            insert.ExecuteNonQuery();
        }

        using (var prune = connection.CreateCommand())
        {
            prune.Transaction = transaction;
            prune.CommandText =
                """
                DELETE FROM snapshots
                WHERE pet_id = $pet
                  AND id NOT IN (SELECT id FROM snapshots WHERE pet_id = $pet ORDER BY id DESC LIMIT $keep);
                """;
            prune.Parameters.AddWithValue("$pet", petId.ToString());
            prune.Parameters.AddWithValue("$keep", SnapshotsToKeep);
            prune.ExecuteNonQuery();
        }

        transaction.Commit();
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Когда по настенным часам сохранён последний снимок питомца (ТЗ §6.3: время отсутствия).
    /// <c>null</c> — снимков нет или последний сохранён до схемы v4, без времени.
    /// </summary>
    public ValueTask<DateTimeOffset?> GetLastSavedAtAsync(PetId petId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var connection = SqliteConnections.Open(_databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT saved_at FROM snapshots WHERE pet_id = $pet ORDER BY id DESC LIMIT 1;";
        command.Parameters.AddWithValue("$pet", petId.ToString());

        return ValueTask.FromResult(command.ExecuteScalar() is string saved ? ParseTime(saved) : (DateTimeOffset?)null);
    }

    /// <summary>
    /// Записывает неизменную часть питомца (ТЗ §5.1) при рождении. Повторная запись того же
    /// питомца ничего не меняет; другой питомец с тем же идентификатором — ошибка.
    /// </summary>
    public ValueTask SavePetAsync(PetIdentity identity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(identity);
        cancellationToken.ThrowIfCancellationRequested();
        identity.Validate();

        using var connection = SqliteConnections.Open(_databasePath);
        using var transaction = connection.BeginTransaction(deferred: false);
        var stored = LoadPets(connection, transaction).FirstOrDefault(p => p.Id == identity.Id);
        if (stored is not null)
        {
            if (stored != identity)
            {
                throw new InvalidOperationException($"Питомец {identity.Id} уже записан с другими данными.");
            }

            transaction.Commit();
            return ValueTask.CompletedTask;
        }

        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText =
            """
            INSERT INTO pets (id, name, born_at, seed, plumage, schema_version)
            VALUES ($id, $name, $born, $seed, $plumage, $version);
            """;
        insert.Parameters.AddWithValue("$id", identity.Id.ToString());
        insert.Parameters.AddWithValue("$name", identity.Name);
        insert.Parameters.AddWithValue("$born", FormatTime(identity.BornAt));
        insert.Parameters.AddWithValue("$seed", unchecked((long)identity.Seed));
        insert.Parameters.AddWithValue("$plumage", (int)identity.Plumage);
        insert.Parameters.AddWithValue("$version", identity.SchemaVersion);
        insert.ExecuteNonQuery();
        transaction.Commit();
        return ValueTask.CompletedTask;
    }

    /// <summary>Питомцы в базе от старшего к младшему.</summary>
    public ValueTask<IReadOnlyList<PetIdentity>> LoadPetsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var connection = SqliteConnections.Open(_databasePath);
        return ValueTask.FromResult(LoadPets(connection, null));
    }

    public ValueTask<long> GetLengthAsync(PetId petId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var connection = SqliteConnections.Open(_databasePath);
        return ValueTask.FromResult(JournalLength(connection, null, petId));
    }

    public ValueTask AppendAsync(
        PetId petId,
        long firstPosition,
        IReadOnlyList<JournalEntry> entries,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entries);
        cancellationToken.ThrowIfCancellationRequested();

        using var connection = SqliteConnections.Open(_databasePath);
        using var transaction = connection.BeginTransaction(deferred: false);
        AppendJournal(connection, transaction, petId, firstPosition, entries);
        transaction.Commit();
        return ValueTask.CompletedTask;
    }

    public async IAsyncEnumerable<JournalEntry> ReadAsync(
        PetId petId,
        long fromPosition,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(fromPosition);

        using var connection = SqliteConnections.Open(_databasePath);
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT tick, type, payload FROM journal WHERE pet_id = $pet AND position >= $from ORDER BY position;";
        command.Parameters.AddWithValue("$pet", petId.ToString());
        command.Parameters.AddWithValue("$from", fromPosition);

        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var payload = reader.IsDBNull(2) ? null : reader.GetString(2);
            yield return new JournalEntry(reader.GetInt64(0), InputEventCodec.Decode(reader.GetString(1), payload));
        }
    }

    private static void AppendJournal(
        SqliteConnection connection,
        SqliteTransaction transaction,
        PetId petId,
        long firstPosition,
        IReadOnlyList<JournalEntry> entries)
    {
        var length = JournalLength(connection, transaction, petId);
        if (firstPosition != length)
        {
            throw new InvalidOperationException(
                $"Журнал питомца {petId} содержит {length} записей, а новые начинаются с позиции {firstPosition}.");
        }

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "INSERT INTO journal (pet_id, position, tick, type, payload) VALUES ($pet, $position, $tick, $type, $payload);";
        var pet = command.Parameters.AddWithValue("$pet", petId.ToString());
        var position = command.Parameters.Add("$position", SqliteType.Integer);
        var tick = command.Parameters.Add("$tick", SqliteType.Integer);
        var type = command.Parameters.Add("$type", SqliteType.Text);
        var payload = command.Parameters.Add("$payload", SqliteType.Text);

        for (var i = 0; i < entries.Count; i++)
        {
            position.Value = firstPosition + i;
            tick.Value = entries[i].Tick;
            var encoded = InputEventCodec.Encode(entries[i].Event);
            type.Value = encoded.Type;
            payload.Value = (object?)encoded.Payload ?? DBNull.Value;
            command.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Длина журнала с рождения. После усечения записей может не остаться вовсе — тогда длина
    /// берётся из последнего снимка: он сохранён вместе с журналом и не длиннее его.
    /// </summary>
    private static long JournalLength(SqliteConnection connection, SqliteTransaction? transaction, PetId petId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            SELECT MAX(
                COALESCE((SELECT MAX(position) + 1 FROM journal WHERE pet_id = $pet), 0),
                COALESCE((SELECT MAX(journal_length) FROM snapshots WHERE pet_id = $pet), 0));
            """;
        command.Parameters.AddWithValue("$pet", petId.ToString());
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>Объём журнала с позиции: данные записей и по 16 байт на ключ и тик.</summary>
    private static long JournalBytesFrom(SqliteConnection connection, SqliteTransaction transaction, string pet, long from)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "SELECT COALESCE(SUM(length(type) + COALESCE(length(payload), 0) + 16), 0) FROM journal WHERE pet_id = $pet AND position >= $from;";
        command.Parameters.AddWithValue("$pet", pet);
        command.Parameters.AddWithValue("$from", from);
        return (long)command.ExecuteScalar()!;
    }

    private static SimulationSnapshot LoadLatestPayload(SqliteConnection connection, SqliteTransaction transaction, string pet)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT payload FROM snapshots WHERE pet_id = $pet ORDER BY id DESC LIMIT 1;";
        command.Parameters.AddWithValue("$pet", pet);
        return SnapshotSerializer.Deserialize((string)command.ExecuteScalar()!);
    }

    private static IReadOnlyList<PetIdentity> LoadPets(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id, name, born_at, seed, plumage, schema_version FROM pets ORDER BY born_at, id;";
        using var reader = command.ExecuteReader();
        var pets = new List<PetIdentity>();
        while (reader.Read())
        {
            var identity = new PetIdentity(
                new PetId(Guid.Parse(reader.GetString(0), CultureInfo.InvariantCulture)),
                reader.GetString(1),
                ParseTime(reader.GetString(2)),
                unchecked((ulong)reader.GetInt64(3)),
                (PlumageVariant)reader.GetInt32(4),
                reader.GetInt32(5));
            identity.Validate();
            pets.Add(identity);
        }

        return pets;
    }

    /// <summary>Время UTC в ISO 8601 с точностью до тика: строки сравниваются в хронологическом порядке.</summary>
    private static string FormatTime(DateTimeOffset time) =>
        time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTime(string text) =>
        new(DateTime.ParseExact(text, "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal), TimeSpan.Zero);

    /// <summary>
    /// Годится ли резервная копия встать на место рабочей базы: непустой файл, который открывается
    /// как база питомца, то есть читается, содержит знакомую схему и проходит <c>quick_check</c>.
    /// Нулевую длину SQLite принимает за новую базу, и питомец начал бы жизнь заново; файл с битым
    /// заголовком открывается как <c>SQLITE_NOTADB</c>; копия с целым заголовком, но битыми
    /// страницами данных прошла бы только <c>quick_check</c> (#95, #110).
    /// </summary>
    private static bool IsUsableBackup(string candidate)
    {
        try
        {
            if (new FileInfo(candidate).Length == 0)
            {
                return false;
            }

            using var connection = SqliteConnections.OpenReadOnly(candidate);
            var version = SqliteConnections.Scalar<int>(connection, "PRAGMA user_version;");
            if (version <= 0 || version > SqliteSchemaMigrator.LatestVersion)
            {
                // Пустая база или схема из будущего приложения — такой кандидат ставить нельзя.
                return false;
            }

            if (!HasExpectedSchema(connection, version, out _))
            {
                // Заголовок и quick_check целы и у базы с выпавшей таблицей: миграция такой копии —
                // no-op, и на место базы встал бы файл, где нечего читать (#95, ревью).
                return false;
            }

            return string.Equals(StoreIntegrity.Verdict(connection), "ok", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        {
            // Битый заголовок, файл недоступен по правам или исчез — пробуем следующую копию,
            // одна нечитаемая копия не должна срывать весь перебор (#95, ревью).
            return false;
        }
    }

    /// <summary>
    /// Структура базы на диске — ожидаемая для её <c>user_version</c>: те же таблицы и столбцы,
    /// что дают миграции до этой версии. Лишние таблицы не мешают: их наличие проверяет сама
    /// миграция при подстановке копии (#95, ревью).
    /// </summary>
    private static bool HasExpectedSchema(string path, out string problem)
    {
        using var connection = SqliteConnections.OpenReadOnly(path);
        var version = SqliteConnections.Scalar<int>(connection, "PRAGMA user_version;");
        return HasExpectedSchema(connection, version, out problem);
    }

    private static bool HasExpectedSchema(SqliteConnection connection, int version, out string problem)
    {
        if (!SqliteSchemaMigrator.ExpectedColumns.TryGetValue(version, out var expected))
        {
            problem = $"версия схемы {version} неизвестна этому хосту (поддержаны 1…{SqliteSchemaMigrator.LatestVersion})";
            return false;
        }

        var actual = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var table in SqliteConnections.Strings(connection, "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';"))
        {
            actual[table] = [];
        }

        foreach (var table in actual.Keys)
        {
            foreach (var column in SqliteConnections.Strings(connection, "SELECT name FROM pragma_table_info($table);", "$table", table))
            {
                actual[table].Add(column);
            }
        }

        foreach (var (table, expectedColumns) in expected)
        {
            if (!actual.TryGetValue(table, out var present))
            {
                problem = $"в базе версии {version} нет таблицы «{table}»";
                return false;
            }

            if (expectedColumns.SetEquals(present))
            {
                continue;
            }

            var extra = string.Join("», «", present.Except(expectedColumns).Order());
            var missing = string.Join("», «", expectedColumns.Except(present).Order());
            problem = $"столбцы таблицы «{table}» не совпадают с версией {version}" +
                (extra.Length > 0 ? $": лишние «{extra}»" : string.Empty) +
                (missing.Length > 0 ? (extra.Length > 0 ? ", " : ": ") + $"недостающие «{missing}»" : string.Empty);
            return false;
        }

        problem = string.Empty;
        return true;
    }

    /// <summary>
    /// Отказ кандидата: копия бита, чужая, не мигрируется или не хранит нужную структуру — пробуем
    /// следующую, старше, а не прерываем весь перебор (#95, ревью). Временные ошибки SQLite отказом
    /// не считаются (#110): их повторяет <see cref="TransientRetry"/>; отмена хоста — тоже не про
    /// копию, её ждёт вызывающий код.
    /// </summary>
    internal static bool IsCandidateRejection(Exception error) =>
        error is not (OperationCanceledException or SqliteException { SqliteErrorCode: 5 or 6 or 10 });

    /// <summary>Убирает спутниковые файлы: горячий журнал SQLite накатил бы поверх следующего файла.</summary>
    private static void ClearSidecars(string path)
    {
        foreach (var sidecar in Sidecars)
        {
            File.Delete(path + sidecar);
        }
    }

    /// <summary>
    /// Откладывает испорченную базу и её журналы (<c>-wal</c>, <c>-shm</c>, <c>-journal</c>) рядом
    /// под именем с временем по <paramref name="clock"/>; возвращает путь. При совпадении имени
    /// берётся следующий суффикс: база не должна теряться на полпути (#111). Горячий
    /// <c>-journal</c>, оставленный рядом, SQLite накатил бы поверх восстановленной копии.
    /// </summary>
    /// <remarks>internal — тесты проверяют набор переносимых файлов без порчи настоящей базы.</remarks>
    internal static string Quarantine(string databasePath, TimeProvider clock)
    {
        var stamp = clock.GetUtcNow().UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var quarantine = databasePath + ".corrupt-" + stamp;
        for (var taken = 2; IsQuarantineTaken(quarantine); taken++)
        {
            quarantine = databasePath + ".corrupt-" + stamp + "-" + taken.ToString(CultureInfo.InvariantCulture);
        }

        File.Move(databasePath, quarantine);
        foreach (var suffix in Sidecars)
        {
            if (File.Exists(databasePath + suffix))
            {
                File.Move(databasePath + suffix, quarantine + suffix);
            }
        }

        return quarantine;
    }

    private static bool IsQuarantineTaken(string quarantine) =>
        File.Exists(quarantine) || Sidecars.Any(suffix => File.Exists(quarantine + suffix));
}
