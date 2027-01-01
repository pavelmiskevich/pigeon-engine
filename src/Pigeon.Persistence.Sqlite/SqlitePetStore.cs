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
public sealed class SqlitePetStore : IPetStore, IWriterStore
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
            Exception? rejected = null;
            string? rejectedName = null;
            var clock = options.Clock ?? TimeProvider.System;
            foreach (var candidate in candidates)
            {
                (string Path, int Attempts, IReadOnlyList<int> Errors) prepared;
                try
                {
                    // Блокировка свежей копии не даёт права откатиться на вчерашнюю.
                    // У проверки и миграции один бюджет повторов и один отчёт.
                    prepared = await TransientRetry.RunAsync(
                        () => PrepareBackupAsync(candidate, databasePath, cancellationToken),
                        options.RetryBudget, delay, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) when (IsCandidateRejection(error))
                {
                    rejected = error;
                    rejectedName = Path.GetFileName(candidate);
                    continue;
                }

                // С этого момента копия пригодна. Ошибка установки относится к рабочему
                // пути и должна дойти до хоста, даже если остались более старые копии.
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var quarantine = InstallBackup(databasePath, prepared.Path, clock);
                    var report = new StoreOpenReport(prepared.Attempts, prepared.Errors, candidate, quarantine);
                    return new SqlitePetStore(databasePath, report, clock);
                }
                finally
                {
                    RemoveStagingFiles(prepared.Path);
                }
            }

            throw new PetStoreCorruptedException(
                $"База питомца «{databasePath}» испорчена (код SQLite {corruption.SqliteExtendedErrorCode}), пригодной резервной копии нет" +
                (rejected is null ? "." : $"; последняя отклонена: «{rejectedName}» — {rejected.Message}"),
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

    public ValueTask<SimulationSnapshot?> LoadLatestAsync(PetId petId, CancellationToken cancellationToken) =>
        ValueTask.FromResult(LoadLatestWithVersion(petId, cancellationToken).Snapshot);

    /// <summary>Читает снимок и его версию для фонового писателя одним запросом. Ноль означает отсутствие снимка.</summary>
    public (SimulationSnapshot? Snapshot, long Version) LoadLatestWithVersion(PetId petId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var connection = SqliteConnections.Open(_databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload, id FROM snapshots WHERE pet_id = $pet ORDER BY id DESC LIMIT 1;";
        command.Parameters.AddWithValue("$pet", petId.ToString());

        using var reader = command.ExecuteReader();
        return reader.Read() ? (SnapshotSerializer.Deserialize(reader.GetString(0)), reader.GetInt64(1)) : (null, 0);
    }

    long IWriterStore.LatestVersion(PetId petId)
    {
        using var connection = SqliteConnections.Open(_databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM snapshots WHERE pet_id = $pet ORDER BY id DESC LIMIT 1;";
        command.Parameters.AddWithValue("$pet", petId.ToString());
        return command.ExecuteScalar() is long id ? id : 0;
    }

    public ValueTask SaveAsync(
        PetId petId,
        SimulationSnapshot snapshot,
        IReadOnlyList<JournalEntry> newJournalEntries,
        CancellationToken cancellationToken)
    {
        SaveCore(petId, snapshot, newJournalEntries, null, null, cancellationToken);
        return ValueTask.CompletedTask;
    }

    long IWriterStore.Save(PetId petId, SimulationSnapshot snapshot, IReadOnlyList<JournalEntry> newJournalEntries,
        long expectedVersion, SimulationSnapshot? previousAttempt, CancellationToken cancellationToken) =>
        SaveCore(petId, snapshot, newJournalEntries, expectedVersion, previousAttempt, cancellationToken);

    private long SaveCore(
        PetId petId,
        SimulationSnapshot snapshot,
        IReadOnlyList<JournalEntry> newJournalEntries,
        long? expectedVersion,
        SimulationSnapshot? previousAttempt,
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

        using (var check = connection.CreateCommand())
        {
            check.Transaction = transaction;
            check.CommandText = "SELECT id, tick, payload FROM snapshots WHERE pet_id = $pet ORDER BY id DESC LIMIT 1;";
            check.Parameters.AddWithValue("$pet", petId.ToString());
            using var reader = check.ExecuteReader();
            var found = reader.Read();
            var version = found ? reader.GetInt64(0) : 0;
            if (expectedVersion.HasValue && version != expectedVersion.Value)
            {
                // Длина журнала и тик не меняются при добавлении ожидающих входов (#94).
                // После потери ответа могла сохраниться и предыдущая попытка этого писателя.
                var stored = found ? reader.GetString(2) : null;
                if (stored == payload && newJournalEntries.Count == 0 && JournalLength(connection, transaction, petId) == firstPosition)
                {
                    return version;
                }

                if (previousAttempt is null || stored != SnapshotSerializer.Serialize(previousAttempt))
                {
                    throw new InvalidOperationException($"Конфликт истории питомца {petId}: версия снимка изменилась с {expectedVersion} на {version}.");
                }
            }

            var storedTick = found ? reader.GetInt64(1) : 0;
            if (snapshot.Tick < storedTick)
            {
                throw new InvalidOperationException(
                    $"В базе уже есть снимок питомца {petId} на тике {storedTick}; сохранение более старого тика {snapshot.Tick} отклонено.");
            }
        }

        AppendJournal(connection, transaction, petId, firstPosition, newJournalEntries);
        long savedVersion;
        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText =
                """
                INSERT INTO snapshots (pet_id, tick, format_version, journal_length, payload, saved_at)
                VALUES ($pet, $tick, $format, $journal, $payload, $saved) RETURNING id;
                """;
            insert.Parameters.AddWithValue("$pet", petId.ToString());
            insert.Parameters.AddWithValue("$tick", snapshot.Tick);
            insert.Parameters.AddWithValue("$format", snapshot.FormatVersion);
            insert.Parameters.AddWithValue("$journal", snapshot.JournalLength);
            insert.Parameters.AddWithValue("$payload", payload);
            insert.Parameters.AddWithValue("$saved", FormatTime(_clock.GetUtcNow()));
            savedVersion = (long)insert.ExecuteScalar()!;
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
        return savedVersion;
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

        InsertPet(connection, transaction, identity);
        transaction.Commit();
        return ValueTask.CompletedTask;
    }

    /// <summary>Восстанавливает все карточки одной транзакцией, если другая сессия ещё не заполнила таблицу.</summary>
    public ValueTask<bool> TryRestorePetsAsync(IReadOnlyList<PetIdentity> pets, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pets);
        cancellationToken.ThrowIfCancellationRequested();
        using var connection = SqliteConnections.Open(_databasePath);
        using var transaction = connection.BeginTransaction(deferred: false);
        if (LoadPets(connection, transaction).Count != 0)
        {
            return ValueTask.FromResult(false);
        }

        foreach (var pet in pets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            pet.Validate();
            InsertPet(connection, transaction, pet);
        }

        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
        return ValueTask.FromResult(true);
    }

    private static void InsertPet(SqliteConnection connection, SqliteTransaction transaction, PetIdentity identity)
    {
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
    }

    /// <summary>Меняет только имя. Конкурирующее переименование не затирается.</summary>
    public PetIdentity RenamePet(PetIdentity current, string name)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(name);
        var changed = current with { Name = name.Trim() };
        changed.Validate();
        using var connection = SqliteConnections.Open(_databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE pets SET name = $new WHERE id = $id AND name = $old;";
        command.Parameters.AddWithValue("$new", changed.Name);
        command.Parameters.AddWithValue("$id", current.Id.ToString());
        command.Parameters.AddWithValue("$old", current.Name);
        if (command.ExecuteNonQuery() != 1)
        {
            throw new InvalidOperationException("Карточка голубя была изменена.");
        }

        return changed;
    }

    /// <summary>Питомцы в базе от старшего к младшему.</summary>
    public ValueTask<IReadOnlyList<PetIdentity>> LoadPetsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var connection = SqliteConnections.Open(_databasePath);
        return ValueTask.FromResult(LoadPets(connection, null));
    }

    /// <summary>
    /// Идентификаторы питомцев, у которых есть снимки в базе, в порядке появления первого снимка
    /// (от старшего к младшему). Нужно, чтобы подхватить питомца из базы до схемы v4, где таблицы
    /// <c>pets</c> ещё не было (#112).
    /// </summary>
    public ValueTask<IReadOnlyList<PetId>> LoadSnapshotPetIdsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var connection = SqliteConnections.Open(_databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT pet_id FROM snapshots GROUP BY pet_id ORDER BY MIN(id), pet_id;";
        using var reader = command.ExecuteReader();
        var ids = new List<PetId>();
        while (reader.Read())
        {
            ids.Add(new PetId(Guid.Parse(reader.GetString(0), CultureInfo.InvariantCulture)));
        }

        return ValueTask.FromResult<IReadOnlyList<PetId>>(ids);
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

    /// <summary>Готовит самостоятельный файл на том же томе. Рабочую базу не трогает.</summary>
    private static async ValueTask<string> PrepareBackupAsync(string candidate, string databasePath, CancellationToken cancellationToken)
    {
        var staging = databasePath + ".restore-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var source = SqliteConnections.OpenReadOnly(candidate))
            {
                // Короткое ожидание внутри провайдера. Дальнейшими повторами управляет TransientRetry.
                source.DefaultTimeout = 1;
                ValidateBackup(source);
                // SQLite копирует содержимое, включая зафиксированные страницы WAL, без
                // атрибутов файла-источника. Даже из копии ReadOnly получаем доступный для записи файл.
                using var destination = SqliteConnections.Open(staging);
                source.BackupDatabase(destination);
            }

            await new SqliteSchemaMigrator(staging).MigrateAsync(cancellationToken).ConfigureAwait(false);
            using var migrated = SqliteConnections.Open(staging);
            ValidateBackup(migrated);
            // До замены оригинала все изменения миграций должны попасть в основной файл.
            if (SqliteConnections.Scalar<int>(migrated, "PRAGMA wal_checkpoint(TRUNCATE);") != 0)
            {
                throw new SqliteException("Журнал временной базы занят.", TransientRetry.Busy);
            }

            return staging;
        }
        catch
        {
            RemoveStagingFiles(staging);
            throw;
        }
    }

    private static void ValidateBackup(SqliteConnection connection)
    {
        var version = SqliteConnections.Scalar<int>(connection, "PRAGMA user_version;");
        if (!HasExpectedSchema(connection, version, out var problem))
        {
            throw new InvalidDataException(problem);
        }

        var verdict = StoreIntegrity.Verdict(connection);
        if (!string.Equals(verdict, "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Копия не прошла проверку целостности: {verdict}");
        }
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
        error is not OperationCanceledException &&
        (error is not SqliteException sqlite || !TransientRetry.IsTransient(sqlite));

    private static void RemoveStagingFiles(string path)
    {
        // У каждой попытки своё имя. Занятый временный файл не испортит следующую
        // попытку, а ошибка его удаления не должна скрывать причину отказа.
        foreach (var suffix in Sidecars.Prepend(string.Empty))
        {
            try
            {
                File.Delete(path + suffix);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Файл может оставаться заблокированным системой после закрытия SQLite.
            }
        }
    }

    /// <summary>
    /// Переносит журналы в карантин и заменяет базу одним вызовом с сохранением оригинала.
    /// При ошибке возвращает уже перенесённые файлы на место (#95, #111).
    /// </summary>
    internal static string InstallBackup(string databasePath, string staging, TimeProvider clock)
    {
        var stamp = clock.GetUtcNow().UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var quarantine = databasePath + ".corrupt-" + stamp;
        for (var taken = 2; IsQuarantineTaken(quarantine); taken++)
        {
            quarantine = databasePath + ".corrupt-" + stamp + "-" + taken.ToString(CultureInfo.InvariantCulture);
        }

        var moved = new Stack<string>();
        try
        {
            foreach (var suffix in Sidecars)
            {
                if (File.Exists(databasePath + suffix))
                {
                    File.Move(databasePath + suffix, quarantine + suffix);
                    moved.Push(suffix);
                }
            }

            File.Replace(staging, databasePath, quarantine);
            return quarantine;
        }
        catch (Exception installationError)
        {
            // На Windows при частичном сбое замены оригинал уже может носить имя копии.
            if (!File.Exists(databasePath) && File.Exists(quarantine))
            {
                moved.Push(string.Empty);
            }

            List<Exception> failures = [installationError];
            foreach (var suffix in moved)
            {
                try
                {
                    File.Move(quarantine + suffix, databasePath + suffix);
                }
                catch (Exception rollbackError) when (rollbackError is IOException or UnauthorizedAccessException)
                {
                    failures.Add(rollbackError);
                }
            }

            if (failures.Count > 1)
            {
                throw new IOException($"Не удалось полностью вернуть файлы из «{quarantine}».", new AggregateException(failures));
            }

            throw;
        }
    }

    private static bool IsQuarantineTaken(string quarantine) =>
        File.Exists(quarantine) || Sidecars.Any(suffix => File.Exists(quarantine + suffix));
}
