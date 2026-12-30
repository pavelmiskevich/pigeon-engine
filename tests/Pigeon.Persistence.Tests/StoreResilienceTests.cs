using Microsoft.Data.Sqlite;
using Pigeon.Core;
using Pigeon.Persistence.Sqlite;
using Pigeon.Simulation;

namespace Pigeon.Persistence.Tests;

/// <summary>Повтор открытия, восстановление испорченной базы и ограничение журнала (#17).</summary>
public sealed class StoreResilienceTests
{
    private const ulong Seed = 0x17_17UL;
    private static readonly PetId Pet = new(Guid.Parse("0d6f2c1a-17aa-4b3e-9c5d-7e8f9a0b1c2d"));
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task TransientIoError_IsRetriedWithGrowingPauses()
    {
        var calls = 0;
        var pauses = new List<TimeSpan>();

        var (result, attempts, errors) = await TransientRetry.RunAsync(
            () => ++calls < 3 ? throw new SqliteException("disk I/O error", 10, 3850) : ValueTask.FromResult(42),
            TimeSpan.FromSeconds(10),
            (pause, _) => { pauses.Add(pause); return Task.CompletedTask; },
            TestContext.Current.CancellationToken);

        Assert.Equal((42, 3), (result, attempts));
        Assert.Equal([3850, 3850], errors);
        Assert.Equal(2, pauses.Count);
        Assert.True(pauses[1] > pauses[0]);
    }

    [Fact]
    public async Task TransientErrorThatOutlastsTheBudget_IsRethrown()
    {
        var pauses = TimeSpan.Zero;

        var error = await Assert.ThrowsAsync<SqliteException>(async () => await TransientRetry.RunAsync<int>(
            () => throw new SqliteException("database is locked", 5),
            TimeSpan.FromSeconds(10),
            (pause, _) => { pauses += pause; return Task.CompletedTask; },
            TestContext.Current.CancellationToken));

        Assert.Equal(5, error.SqliteErrorCode);
        Assert.InRange(pauses, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Corruption_IsNotRetried()
    {
        var calls = 0;

        await Assert.ThrowsAsync<SqliteException>(async () => await TransientRetry.RunAsync<int>(
            () => { calls++; throw new SqliteException("file is not a database", 26); },
            TimeSpan.FromSeconds(10),
            (_, _) => Task.CompletedTask,
            TestContext.Current.CancellationToken));

        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(5)] // SQLITE_BUSY
    [InlineData(6)] // SQLITE_LOCKED
    [InlineData(10)] // SQLITE_IOERR
    public void CandidateRejection_TransientSqliteError_IsNotRejectionOfTheCopy(int code)
    {
        // Временная ошибка — не приговор копии: иначе копия, которую секунду держал антивирус,
        // выглядела бы испорченной, а хост потерял бы её из-за мимолётной блокировки (#110, #95).
        Assert.False(SqlitePetStore.IsCandidateRejection(new SqliteException("database is locked", code)));
    }

    [Fact]
    public void CandidateRejection_Cancellation_IsNotRejectionOfTheCopy() =>
        Assert.False(SqlitePetStore.IsCandidateRejection(new OperationCanceledException()));

    [Fact]
    public void CandidateRejection_MigrationErrorAndForeignSchema_RejectTheCopy()
    {
        // duplicate column name — SQLITE_ERROR: копия не мигрируется, пробуем следующую (#95, ревью).
        Assert.True(SqlitePetStore.IsCandidateRejection(new SqliteException("table pets already exists", 1)));
        Assert.True(SqlitePetStore.IsCandidateRejection(new SqliteException("file is not a database", 26)));
        Assert.True(SqlitePetStore.IsCandidateRejection(new InvalidDataException("в копии нет нужных таблиц")));
        Assert.True(SqlitePetStore.IsCandidateRejection(new NotSupportedException("схема из будущей версии")));
    }

    [Fact]
    public void Verdict_TransientLock_PropagatesTransientCodeWithoutCorruptionDisguise()
    {
        // Здоровая база под временной блокировкой писателя: quick_check спотыкается о
        // SQLITE_LOCKED, и она обязана дойти до повторов TransientRetry своим кодом. Иначе
        // OpenAsync увидит «порчу», уведёт живую базу в карантин и откатит к старой копии (#110, ревью).
        // Общий кэш (Cache=Shared) даёт детерминированный SQLITE_LOCKED без ожидания busy_timeout.
        using var db = new TestDatabase();
        CreatePlainDatabase(db.Path);
        using var blocker = OpenSharedCacheConnection(db.Path);
        using (var command = blocker.CreateCommand())
        {
            command.CommandText = "BEGIN IMMEDIATE; INSERT INTO t VALUES (1);";
            command.ExecuteNonQuery();
        }

        using var reader = OpenSharedCacheConnection(db.Path);
        var error = Assert.Throws<SqliteException>(() => StoreIntegrity.Verdict(reader));

        Assert.True(TransientRetry.IsTransient(error), $"ожидалась временная ошибка, получен код {error.SqliteErrorCode}: {error.Message}");
        Assert.False(TransientRetry.IsCorruption(error), "временная ошибка не должна выглядеть как порча");
    }

    [Fact]
    public async Task OpenAsync_DatabaseUnderExclusiveLock_KeepsHealthyDatabaseInPlace()
    {
        // Открытие хостом живой базы под эксклюзивной блокировкой другой связи: временная
        // ошибка — не порча, база остаётся на месте, карантин и откат не заводятся (#110, ревью).
        using var db = new TestDatabase();
        var store = await SqlitePetStore.OpenAsync(db.Path, TestContext.Current.CancellationToken);
        var simulation = TestDatabase.RunSimulation(Seed, 300);
        await store.SaveAsync(Pet, simulation.CreateSnapshot(), simulation.Journal, TestContext.Current.CancellationToken);

        using var blocker = OpenPlainConnection(db.Path);
        HoldExclusiveLock(blocker, "SELECT count(*) FROM snapshots;");

        var error = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await SqlitePetStore.OpenAsync(
                db.Path,
                new StoreOpenOptions(RetryFor: TimeSpan.FromMilliseconds(200)),
                TestContext.Current.CancellationToken);
        });

        var sqlite = Assert.IsAssignableFrom<SqliteException>(error);
        Assert.True(TransientRetry.IsTransient(sqlite), $"ожидалась временная ошибка, получен код {sqlite.SqliteErrorCode}: {sqlite.Message}");
        Assert.True(File.Exists(db.Path), "здоровая база обязана остаться на месте");
        Assert.Empty(Directory.GetFiles(db.Directory, Path.GetFileName(db.Path) + ".corrupt-*"));
    }

    /// <summary>База вне WAL с таблицей для блокировщика: в журнале DELETE читатель честно спотыкается о блокировку.</summary>
    private static void CreatePlainDatabase(string databasePath)
    {
        using var connection = OpenPlainConnection(databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE t (x); INSERT INTO t VALUES (0);";
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Захватывает и удерживает эксклюзивную блокировку файла: в режиме EXCLUSIVE она не
    /// отпускается до закрытия соединения.
    /// </summary>
    private static void HoldExclusiveLock(SqliteConnection blocker, string access)
    {
        using (var pragma = blocker.CreateCommand())
        {
            pragma.CommandText = "PRAGMA locking_mode = EXCLUSIVE;";
            pragma.ExecuteNonQuery();
        }

        using var command = blocker.CreateCommand();
        command.CommandText = access;
        command.ExecuteNonQuery();
    }

    private static SqliteConnection OpenPlainConnection(string databasePath)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        connection.Open();
        return connection;
    }

    /// <summary>
    /// Соединение с общим кэшем: конфликты таблиц в нём — <c>SQLITE_LOCKED</c> почти сразу,
    /// короткий <c>DefaultTimeout</c> убирает из ожидания лишние полминуты.
    /// </summary>
    private static SqliteConnection OpenSharedCacheConnection(string databasePath)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
            DefaultTimeout = 1,
        }.ToString());
        connection.Open();
        return connection;
    }

    [Fact]
    public async Task CorruptedDatabase_IsRestoredFromTheLatestBackupAndKeptAside()
    {
        using var db = new TestDatabase();
        var store = await SqlitePetStore.OpenAsync(db.Path, TestContext.Current.CancellationToken);
        var simulation = TestDatabase.RunSimulation(Seed, 1200);
        await store.SaveAsync(Pet, simulation.CreateSnapshot(), simulation.Journal, TestContext.Current.CancellationToken);
        var backups = Path.Combine(db.Directory, "backups");
        var backup = new SqliteBackupRotator(db.Path, backups).CreateBackup(Now);
        await File.WriteAllTextAsync(db.Path, new string('x', 8192), TestContext.Current.CancellationToken);

        var restored = await SqlitePetStore.OpenAsync(db.Path, new StoreOpenOptions(backups), TestContext.Current.CancellationToken);

        Assert.Equal(backup, restored.OpenReport.RestoredFrom);
        Assert.True(File.Exists(restored.OpenReport.QuarantinedTo), "испорченная база отложена рядом");
        Assert.Equal(simulation.Tick, (await restored.LoadLatestAsync(Pet, TestContext.Current.CancellationToken))!.Tick);
    }

    [Fact]
    public async Task CorruptedDatabaseWithoutBackups_IsAClearError()
    {
        using var db = new TestDatabase();
        await File.WriteAllTextAsync(db.Path, new string('x', 8192), TestContext.Current.CancellationToken);

        var error = await Assert.ThrowsAsync<PetStoreCorruptedException>(async () =>
            await SqlitePetStore.OpenAsync(db.Path, new StoreOpenOptions(Path.Combine(db.Directory, "backups")), TestContext.Current.CancellationToken));

        Assert.Contains(db.Path, error.Message, StringComparison.Ordinal);
        Assert.IsType<SqliteException>(error.InnerException);
    }

    [Fact]
    public async Task DamagedDataPages_AreRestoredFromTheLatestBackup()
    {
        // Заголовок страницы 1 цел, данные битые: открытие обязано это заметить и восстановить
        // базу из копии, иначе хост падает на первой же загрузке питомца (#110).
        using var db = new TestDatabase();
        var store = await SqlitePetStore.OpenAsync(db.Path, TestContext.Current.CancellationToken);
        var simulation = TestDatabase.RunSimulation(Seed, 1200);
        await store.SaveAsync(Pet, simulation.CreateSnapshot(), simulation.Journal, TestContext.Current.CancellationToken);
        var backups = Path.Combine(db.Directory, "backups");
        var backup = new SqliteBackupRotator(db.Path, backups).CreateBackup(Now);
        TestDatabase.DamageDataPages(db.Path);

        var restored = await SqlitePetStore.OpenAsync(db.Path, new StoreOpenOptions(backups), TestContext.Current.CancellationToken);

        Assert.Equal(backup, restored.OpenReport.RestoredFrom);
        Assert.Equal(simulation.Tick, (await restored.LoadLatestAsync(Pet, TestContext.Current.CancellationToken))!.Tick);
    }

    private static async Task<(string Backups, string Fresh)> PrepareRestorationAsync(TestDatabase db)
    {
        var token = TestContext.Current.CancellationToken;
        var store = await SqlitePetStore.OpenAsync(db.Path, token);
        var backups = Path.Combine(db.Directory, "backups");
        var rotator = new SqliteBackupRotator(db.Path, backups);
        rotator.CreateBackup(Now.AddDays(-1));
        var simulation = TestDatabase.RunSimulation(Seed, 300);
        await store.SaveAsync(Pet, simulation.CreateSnapshot(), simulation.Journal, token);
        var fresh = rotator.CreateBackup(Now);
        await File.WriteAllTextAsync(db.Path, new string('x', 8192), token);
        return (backups, fresh);
    }

    [Fact]
    public async Task Restoration_LockedSidecar_PreservesOriginalAndAllowsAnotherOpen()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // На Unix открытый файл можно переименовать.
        }

        using var db = new TestDatabase();
        var (backups, fresh) = await PrepareRestorationAsync(db);
        var token = TestContext.Current.CancellationToken;
        var original = await File.ReadAllBytesAsync(db.Path, token);
        var options = new StoreOpenOptions(backups);
        using (File.Open(db.Path + "-shm", FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            var error = await Assert.ThrowsAnyAsync<IOException>(async () =>
                await SqlitePetStore.OpenAsync(db.Path, options, token));

            Assert.True(File.Exists(db.Path));
            Assert.Equal(original, await File.ReadAllBytesAsync(db.Path, token));
            Assert.IsNotType<PetStoreCorruptedException>(error);
            Assert.Empty(Directory.GetFiles(db.Directory, "*.corrupt-*"));
        }

        var restored = await SqlitePetStore.OpenAsync(db.Path, options, token);
        Assert.Equal(fresh, restored.OpenReport.RestoredFrom);
        Assert.Equal(300, (await restored.LoadLatestAsync(Pet, token))!.Tick);
    }

    [Fact]
    public async Task Restoration_LegacyBackup_InstallsMigratedDataInWalMode()
    {
        using var db = new TestDatabase();
        var token = TestContext.Current.CancellationToken;
        TestDatabase.CreateFromFixture(db.Path, "schema-v1.sql");
        var backups = Path.Combine(db.Directory, "backups");
        var backup = new SqliteBackupRotator(db.Path, backups).CreateBackup(Now);
        await File.WriteAllTextAsync(db.Path, new string('x', 8192), token);

        var restored = await SqlitePetStore.OpenAsync(db.Path, new StoreOpenOptions(backups), token);

        Assert.Equal(backup, restored.OpenReport.RestoredFrom);
        // Проверяем до первого запроса хранилища, который сам включает WAL.
        Assert.Equal("wal", TestDatabase.Query(db.Path, "PRAGMA journal_mode;"));
        Assert.Equal("2", TestDatabase.Query(db.Path, "SELECT max(journal_length) FROM snapshots;"));
        Assert.Equal("1", TestDatabase.Query(backup, "PRAGMA user_version;"));
        Assert.Empty(Directory.GetFiles(db.Directory, "*.restore*"));
    }

    [Fact]
    public async Task Restoration_ReadOnlyBackup_RestoresLatestWithoutChangingSource()
    {
        using var db = new TestDatabase();
        var (backups, fresh) = await PrepareRestorationAsync(db);
        var token = TestContext.Current.CancellationToken;
        var attributes = File.GetAttributes(fresh);
        File.SetAttributes(fresh, attributes | FileAttributes.ReadOnly);
        try
        {
            var restored = await SqlitePetStore.OpenAsync(db.Path, new StoreOpenOptions(backups), token);
            Assert.Equal(fresh, restored.OpenReport.RestoredFrom);
            Assert.Equal(300, (await restored.LoadLatestAsync(Pet, token))!.Tick);
            Assert.True(new FileInfo(fresh).IsReadOnly);
            Assert.False(new FileInfo(db.Path).IsReadOnly);
            Assert.Empty(Directory.GetFiles(db.Directory, "*.restore*"));
        }
        finally
        {
            File.SetAttributes(fresh, attributes);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restoration_BusyFreshBackup_NeverSilentlyRestoresOlderData(bool allowRetry)
    {
        using var db = new TestDatabase();
        var (backups, fresh) = await PrepareRestorationAsync(db);
        var token = TestContext.Current.CancellationToken;
        using var blocker = OpenPlainConnection(fresh);
        using var command = blocker.CreateCommand();
        command.CommandText = "BEGIN EXCLUSIVE;";
        command.ExecuteNonQuery();

        if (!allowRetry)
        {
            var error = await Assert.ThrowsAsync<SqliteException>(async () =>
                await SqlitePetStore.OpenAsync(db.Path, new StoreOpenOptions(backups, TimeSpan.Zero), token));
            Assert.True(TransientRetry.IsTransient(error));
            Assert.Equal(new string('x', 8192), await File.ReadAllTextAsync(db.Path, token));
            Assert.Empty(Directory.GetFiles(db.Directory, "*.corrupt-*"));
            return;
        }

        // Снимаем блокировку при первом повторе, без гонки с таймером.
        var restored = await SqlitePetStore.OpenAsync(db.Path, new StoreOpenOptions(backups),
            (_, _) => { blocker.Close(); return Task.CompletedTask; }, token);

        Assert.Equal(fresh, restored.OpenReport.RestoredFrom);
        Assert.Equal(2, restored.OpenReport.Attempts);
        Assert.Equal(TransientRetry.Busy, Assert.Single(restored.OpenReport.TransientErrors) & 0xff);
        Assert.Equal(300, (await restored.LoadLatestAsync(Pet, token))!.Tick);
    }

    [Fact]
    public async Task Restoration_SkipsTheFreshBackupWithADamagedHeaderAndTakesTheUsableOne()
    {
        using var db = new TestDatabase();
        var store = await SqlitePetStore.OpenAsync(db.Path, TestContext.Current.CancellationToken);
        var simulation = TestDatabase.RunSimulation(Seed, 1200);
        await store.SaveAsync(Pet, simulation.CreateSnapshot(), simulation.Journal, TestContext.Current.CancellationToken);
        var backups = Path.Combine(db.Directory, "backups");
        var rotator = new SqliteBackupRotator(db.Path, backups);
        var older = rotator.CreateBackup(Now.AddDays(-1));
        var fresher = rotator.CreateBackup(Now);
        await WriteOverAsync(fresher, "это не база данных", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(db.Path, new string('x', 8192), TestContext.Current.CancellationToken);

        var restored = await SqlitePetStore.OpenAsync(db.Path, new StoreOpenOptions(backups), TestContext.Current.CancellationToken);

        Assert.Equal(older, restored.OpenReport.RestoredFrom);
        Assert.Equal(simulation.Tick, (await restored.LoadLatestAsync(Pet, TestContext.Current.CancellationToken))!.Tick);
        Assert.True(File.Exists(fresher), "отброшенная копия остаётся в каталоге копий");
    }

    [Fact]
    public async Task Restoration_SkipsTheEmptyBackupAndTakesTheUsableOne()
    {
        using var db = new TestDatabase();
        var store = await SqlitePetStore.OpenAsync(db.Path, TestContext.Current.CancellationToken);
        var simulation = TestDatabase.RunSimulation(Seed, 1200);
        await store.SaveAsync(Pet, simulation.CreateSnapshot(), simulation.Journal, TestContext.Current.CancellationToken);
        var backups = Path.Combine(db.Directory, "backups");
        var rotator = new SqliteBackupRotator(db.Path, backups);
        var older = rotator.CreateBackup(Now.AddDays(-1));
        var fresher = rotator.CreateBackup(Now);
        await File.WriteAllBytesAsync(fresher, [], TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(db.Path, new string('x', 8192), TestContext.Current.CancellationToken);

        var restored = await SqlitePetStore.OpenAsync(db.Path, new StoreOpenOptions(backups), TestContext.Current.CancellationToken);

        Assert.Equal(older, restored.OpenReport.RestoredFrom);
        Assert.Equal(simulation.Tick, (await restored.LoadLatestAsync(Pet, TestContext.Current.CancellationToken))!.Tick);
    }

    [Fact]
    public async Task DamagedDataPagesWithoutBackups_AreAClearError()
    {
        using var db = new TestDatabase();
        var store = await SqlitePetStore.OpenAsync(db.Path, TestContext.Current.CancellationToken);
        var simulation = TestDatabase.RunSimulation(Seed, 400);
        await store.SaveAsync(Pet, simulation.CreateSnapshot(), simulation.Journal, TestContext.Current.CancellationToken);
        TestDatabase.DamageDataPages(db.Path);

        var error = await Assert.ThrowsAsync<PetStoreCorruptedException>(async () =>
            await SqlitePetStore.OpenAsync(db.Path, new StoreOpenOptions(Path.Combine(db.Directory, "backups")), TestContext.Current.CancellationToken));

        Assert.Contains(db.Path, error.Message, StringComparison.Ordinal);
        Assert.IsType<SqliteException>(error.InnerException);
    }

    [Fact]
    public async Task Restoration_WithoutASingleUsableBackup_KeepsTheOriginalAndEveryCopy()
    {
        using var db = new TestDatabase();
        var store = await SqlitePetStore.OpenAsync(db.Path, TestContext.Current.CancellationToken);
        var simulation = TestDatabase.RunSimulation(Seed, 1200);
        await store.SaveAsync(Pet, simulation.CreateSnapshot(), simulation.Journal, TestContext.Current.CancellationToken);
        var backups = Path.Combine(db.Directory, "backups");
        var rotator = new SqliteBackupRotator(db.Path, backups);
        var before = new[] { rotator.CreateBackup(Now.AddDays(-1)), rotator.CreateBackup(Now) };
        foreach (var copy in before)
        {
            await File.WriteAllBytesAsync(copy, [], TestContext.Current.CancellationToken);
        }

        await File.WriteAllTextAsync(db.Path, new string('x', 8192), TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<PetStoreCorruptedException>(async () =>
            await SqlitePetStore.OpenAsync(db.Path, new StoreOpenOptions(backups), TestContext.Current.CancellationToken));

        Assert.True(File.Exists(db.Path), "испорченная база остаётся на месте — её можно починить вручную");
        Assert.Equal(before.Order().ToList(), Directory.EnumerateFiles(backups).Order().ToList());
    }

    [Fact]
    public async Task Restoration_SkipsTheFreshBackupWithDamagedDataPagesAndTakesTheUsableOne()
    {
        // Заголовок свежей копии цел, страницы данных битые: кандидат обязан отвалиться ещё до
        // карантина и установки, а на место базы встать должна старшая исправная копия (#95, ревью).
        using var db = new TestDatabase();
        var store = await SqlitePetStore.OpenAsync(db.Path, TestContext.Current.CancellationToken);
        var simulation = TestDatabase.RunSimulation(Seed, 1200);
        await store.SaveAsync(Pet, simulation.CreateSnapshot(), simulation.Journal, TestContext.Current.CancellationToken);
        var backups = Path.Combine(db.Directory, "backups");
        var rotator = new SqliteBackupRotator(db.Path, backups);
        var older = rotator.CreateBackup(Now.AddDays(-1));
        var fresher = rotator.CreateBackup(Now);
        TestDatabase.DamageDataPages(fresher);
        await File.WriteAllTextAsync(db.Path, new string('x', 8192), TestContext.Current.CancellationToken);

        var restored = await SqlitePetStore.OpenAsync(db.Path, new StoreOpenOptions(backups), TestContext.Current.CancellationToken);

        Assert.Equal(older, restored.OpenReport.RestoredFrom);
        Assert.Equal(simulation.Tick, (await restored.LoadLatestAsync(Pet, TestContext.Current.CancellationToken))!.Tick);
        Assert.True(File.Exists(fresher), "отброшенная копия остаётся в каталоге копий");
    }

    [Fact]
    public async Task Restoration_WhenEveryBackupHasDamagedDataPages_KeepsTheOriginalInPlace()
    {
        // Все копии с целым заголовком, но битыми страницами данных: ни одна не пригодна,
        // поэтому оригинал обязан остаться на своём пути — перебор не имеет права ни карантинить
        // его, ни ставить на место базы непроверенного кандидата (#95, ревью).
        using var db = new TestDatabase();
        var store = await SqlitePetStore.OpenAsync(db.Path, TestContext.Current.CancellationToken);
        var simulation = TestDatabase.RunSimulation(Seed, 1200);
        await store.SaveAsync(Pet, simulation.CreateSnapshot(), simulation.Journal, TestContext.Current.CancellationToken);
        var backups = Path.Combine(db.Directory, "backups");
        var rotator = new SqliteBackupRotator(db.Path, backups);
        var copies = new[] { rotator.CreateBackup(Now.AddDays(-1)), rotator.CreateBackup(Now) };
        foreach (var copy in copies)
        {
            TestDatabase.DamageDataPages(copy);
        }

        TestDatabase.DamageDataPages(db.Path);
        var original = await File.ReadAllBytesAsync(db.Path, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<PetStoreCorruptedException>(async () =>
            await SqlitePetStore.OpenAsync(db.Path, new StoreOpenOptions(backups), TestContext.Current.CancellationToken));

        Assert.Equal(original, await File.ReadAllBytesAsync(db.Path, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.EnumerateFiles(db.Directory, "*.corrupt-*"));
        Assert.Equal(copies.Order().ToList(), Directory.EnumerateFiles(backups).Order().ToList());
    }

    [Fact]
    public async Task Restoration_SkipsTheFreshBackupWithoutTheSnapshotTableAndTakesTheUsableOne()
    {
        // Копия с целым заголовком, но без таблицы снимков: версия схемы на месте, quick_check — ok,
        // миграция ничего не делает. Пригодность решает структура схемы, иначе хранилище встанет
        // на копию, где читать нечего, и потеряет снимок (#95, ревью).
        using var db = new TestDatabase();
        var store = await SqlitePetStore.OpenAsync(db.Path, TestContext.Current.CancellationToken);
        var simulation = TestDatabase.RunSimulation(Seed, 1200);
        await store.SaveAsync(Pet, simulation.CreateSnapshot(), simulation.Journal, TestContext.Current.CancellationToken);
        var backups = Path.Combine(db.Directory, "backups");
        var rotator = new SqliteBackupRotator(db.Path, backups);
        var older = rotator.CreateBackup(Now.AddDays(-1));
        var fresher = rotator.CreateBackup(Now);
        TestDatabase.Execute(fresher, "DROP TABLE snapshots;");
        await File.WriteAllTextAsync(db.Path, new string('x', 8192), TestContext.Current.CancellationToken);

        var restored = await SqlitePetStore.OpenAsync(db.Path, new StoreOpenOptions(backups), TestContext.Current.CancellationToken);

        Assert.Equal(older, restored.OpenReport.RestoredFrom);
        Assert.Equal(simulation.Tick, (await restored.LoadLatestAsync(Pet, TestContext.Current.CancellationToken))!.Tick);
        Assert.True(File.Exists(fresher), "отброшенная копия остаётся в каталоге копий");
    }

    [Fact]
    public async Task Restoration_SkipsTheBackupThatFailsToMigrateAndTakesTheUsableOne()
    {
        // Свежая копия помечена версией 3 при структуре 4 и с уже существующей таблицей pets:
        // проверку пригодности она проходит, но миграция v3→v4 падает на «table pets already
        // exists». Это отказ кандидата, а не конец перебора — обязана встать старшая копия (#95, ревью).
        using var db = new TestDatabase();
        var store = await SqlitePetStore.OpenAsync(db.Path, TestContext.Current.CancellationToken);
        var simulation = TestDatabase.RunSimulation(Seed, 1200);
        await store.SaveAsync(Pet, simulation.CreateSnapshot(), simulation.Journal, TestContext.Current.CancellationToken);
        var backups = Path.Combine(db.Directory, "backups");
        var rotator = new SqliteBackupRotator(db.Path, backups);
        var older = rotator.CreateBackup(Now.AddDays(-1));
        var fresher = rotator.CreateBackup(Now);
        TestDatabase.Execute(fresher, "PRAGMA user_version = 3; ALTER TABLE snapshots DROP COLUMN saved_at;");
        await File.WriteAllTextAsync(db.Path, new string('x', 8192), TestContext.Current.CancellationToken);

        var restored = await SqlitePetStore.OpenAsync(db.Path, new StoreOpenOptions(backups), TestContext.Current.CancellationToken);

        Assert.Equal(older, restored.OpenReport.RestoredFrom);
        Assert.Equal(simulation.Tick, (await restored.LoadLatestAsync(Pet, TestContext.Current.CancellationToken))!.Tick);
        Assert.True(File.Exists(fresher), "отброшенная копия остаётся в каталоге копий");
    }

    [Fact]
    public async Task Restoration_WhenNoBackupHasTheStoredSchema_KeepsTheOriginalInPlace()
    {
        // Все копии без таблицы снимков: ни одна не годится ещё до постановки, поэтому оригинал
        // обязан остаться на своём пути, копии — в своём каталоге, а карантин — не появиться (#95, ревью).
        using var db = new TestDatabase();
        var store = await SqlitePetStore.OpenAsync(db.Path, TestContext.Current.CancellationToken);
        var simulation = TestDatabase.RunSimulation(Seed, 1200);
        await store.SaveAsync(Pet, simulation.CreateSnapshot(), simulation.Journal, TestContext.Current.CancellationToken);
        var backups = Path.Combine(db.Directory, "backups");
        var rotator = new SqliteBackupRotator(db.Path, backups);
        var copies = new[] { rotator.CreateBackup(Now.AddDays(-1)), rotator.CreateBackup(Now) };
        foreach (var copy in copies)
        {
            TestDatabase.Execute(copy, "DROP TABLE snapshots;");
        }

        await File.WriteAllTextAsync(db.Path, new string('x', 8192), TestContext.Current.CancellationToken);
        var original = await File.ReadAllBytesAsync(db.Path, TestContext.Current.CancellationToken);

        var error = await Assert.ThrowsAsync<PetStoreCorruptedException>(async () =>
            await SqlitePetStore.OpenAsync(db.Path, new StoreOpenOptions(backups), TestContext.Current.CancellationToken));

        Assert.Contains("пригодной резервной копии нет", error.Message);
        Assert.Contains(Path.GetFileName(copies[0]), error.Message);
        Assert.Contains("snapshots", error.Message);
        Assert.Equal(original, await File.ReadAllBytesAsync(db.Path, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.EnumerateFiles(db.Directory, "*.corrupt-*"));
        Assert.Equal(copies.Order().ToList(), Directory.EnumerateFiles(backups).Order().ToList());
    }

    [Fact]
    public async Task Restoration_WhenNoBackupMigrates_KeepsTheOriginalInPlace()
    {
        // Все копии проходят проверку пригодности, но не мигрируются (версия 3 при структуре 4
        // и занятом имени pets): перебор обязан дойти до конца и честно отказать последней
        // причиной, не трогая ни оригинал, ни копии (#95, ревью).
        using var db = new TestDatabase();
        var store = await SqlitePetStore.OpenAsync(db.Path, TestContext.Current.CancellationToken);
        var simulation = TestDatabase.RunSimulation(Seed, 1200);
        await store.SaveAsync(Pet, simulation.CreateSnapshot(), simulation.Journal, TestContext.Current.CancellationToken);
        var backups = Path.Combine(db.Directory, "backups");
        var rotator = new SqliteBackupRotator(db.Path, backups);
        var copies = new[] { rotator.CreateBackup(Now.AddDays(-1)), rotator.CreateBackup(Now) };
        foreach (var copy in copies)
        {
            TestDatabase.Execute(copy, "PRAGMA user_version = 3; ALTER TABLE snapshots DROP COLUMN saved_at;");
        }

        await File.WriteAllTextAsync(db.Path, new string('x', 8192), TestContext.Current.CancellationToken);
        var original = await File.ReadAllBytesAsync(db.Path, TestContext.Current.CancellationToken);

        var error = await Assert.ThrowsAsync<PetStoreCorruptedException>(async () =>
            await SqlitePetStore.OpenAsync(db.Path, new StoreOpenOptions(backups), TestContext.Current.CancellationToken));

        Assert.Contains("последняя отклонена", error.Message);
        var inner = Assert.IsType<SqliteException>(error.InnerException);
        Assert.Equal(1, inner.SqliteErrorCode);
        Assert.False(TransientRetry.IsTransient(inner), "ошибка миграции не временная: перебор её не повторяет");
        Assert.Equal(original, await File.ReadAllBytesAsync(db.Path, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.EnumerateFiles(db.Directory, "*.corrupt-*"));
        Assert.Equal(copies.Order().ToList(), Directory.EnumerateFiles(backups).Order().ToList());
    }

    /// <summary>Затирает начало файла произвольным текстом: заголовок SQLite больше не читается.</summary>
    private static async Task WriteOverAsync(string path, string text, CancellationToken cancellationToken)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
        await file.WriteAsync(System.Text.Encoding.UTF8.GetBytes(text), cancellationToken);
    }

    [Fact]
    public async Task TrimmingBySize_KeepsTheLoadedStateAndReplayFromTheOldestSnapshot()
    {
        using var db = new TestDatabase();
        var (store, simulation) = await LiveAsync(db.Path, saves: 10);
        var latestBefore = PigeonSimulation.Restore((await store.LoadLatestAsync(Pet, TestContext.Current.CancellationToken))!).ComputeStateHash();
        var journalBefore = await store.GetLengthAsync(Pet, TestContext.Current.CancellationToken);

        var result = await store.TrimJournalAsync(Pet, new JournalRetention(MaxBytes: 300, MaxAge: TimeSpan.FromDays(365)), TestContext.Current.CancellationToken);

        Assert.InRange(result.SnapshotsRemoved, 1, 9);
        Assert.True(result.EntriesRemoved > 0);
        var latest = (await store.LoadLatestAsync(Pet, TestContext.Current.CancellationToken))!;
        Assert.Equal(latestBefore, PigeonSimulation.Restore(latest).ComputeStateHash());
        Assert.Equal(journalBefore, await store.GetLengthAsync(Pet, TestContext.Current.CancellationToken));

        // Воспроизведение — с самого старого оставшегося снимка по хвосту журнала.
        var oldest = (await store.LoadOldestAsync(Pet, TestContext.Current.CancellationToken))!;
        Assert.Equal(result.ReplayFrom, new ReplayStart(oldest.Tick, oldest.JournalLength));
        var tail = await store.ReadAsync(Pet, oldest.JournalLength, TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(latestBefore, PigeonSimulation.ReplayFrom(oldest, tail, latest.Tick).ComputeStateHash());
        Assert.Equal(simulation.ComputeStateHash(), latestBefore);
    }

    [Fact]
    public async Task TrimmingByAge_LeavesTheLatestSnapshotAndTheStoreKeepsSaving()
    {
        using var db = new TestDatabase();
        var (store, simulation) = await LiveAsync(db.Path, saves: 5);

        // Снимки идут через 1000 тиков (100 с): моложе 150 с от последнего — только два.
        var result = await store.TrimJournalAsync(Pet, new JournalRetention(MaxBytes: long.MaxValue, MaxAge: TimeSpan.FromSeconds(150)), TestContext.Current.CancellationToken);

        Assert.Equal(3, result.SnapshotsRemoved);
        Assert.Equal(simulation.Tick - 1000, result.ReplayFrom!.Tick);

        // Журнал после усечения продолжается с той же позиции.
        var saved = simulation.JournalLength;
        Advance(simulation);
        await store.SaveAsync(Pet, simulation.CreateSnapshot(), simulation.GetJournalFrom(saved), TestContext.Current.CancellationToken);
        Assert.Equal(simulation.JournalLength, await store.GetLengthAsync(Pet, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task JournalTrimmedToNothing_StillKnowsItsLength()
    {
        using var db = new TestDatabase();
        var (store, simulation) = await LiveAsync(db.Path, saves: 3);

        await store.TrimJournalAsync(Pet, new JournalRetention(MaxBytes: 0, MaxAge: TimeSpan.Zero), TestContext.Current.CancellationToken);

        Assert.Equal("0", TestDatabase.Query(db.Path, "SELECT COUNT(*) FROM journal;"));
        Assert.Equal(simulation.JournalLength, await store.GetLengthAsync(Pet, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task LongHistoryWithinMaxAge_KeepsHourlyAnchorsAndFullJournal_AndTrimsOlderThanMaxAge()
    {
        using var db = new TestDatabase();
        var token = TestContext.Current.CancellationToken;
        var store = await SqlitePetStore.OpenAsync(db.Path, token);
        var simulation = new PigeonSimulation(Seed, SimulationOptions.Desktop);
        long saved = 0;

        // Начальный снимок при рождении (как делает PetSession при первом запуске).
        await store.SaveAsync(Pet, simulation.CreateSnapshot(), [], token);

        // 60 сохранений по 1 минуте (600 тиков): 1 час жизни, журнал значительно меньше 50 МБ.
        for (var minute = 0; minute < 60; minute++)
        {
            simulation.Submit(new UserPoked());
            simulation.RunTicks(600);
            await store.SaveAsync(Pet, simulation.CreateSnapshot(), simulation.GetJournalFrom(saved), token);
            saved = simulation.JournalLength;
        }

        var withinMaxAge = await store.TrimJournalAsync(Pet, JournalRetention.Default, token);
        Assert.Equal(0, withinMaxAge.SnapshotsRemoved);
        Assert.Equal(0, withinMaxAge.EntriesRemoved);

        var snapshotCount = int.Parse(
            TestDatabase.Query(db.Path, "SELECT COUNT(*) FROM snapshots;"),
            System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(snapshotCount, 2, 12);

        var oldest = (await store.LoadOldestAsync(Pet, token))!;
        Assert.Equal(0, oldest.Tick);
        var latest = (await store.LoadLatestAsync(Pet, token))!;
        var tail = await store.ReadAsync(Pet, oldest.JournalLength, token).ToListAsync(token);
        Assert.Equal(simulation.ComputeStateHash(), PigeonSimulation.ReplayFrom(oldest, tail, latest.Tick).ComputeStateHash());

        // Добавляем ещё 2 часа (20 сохранений по 6 минут) и усекаем по MaxAge = 90 минут.
        for (var step = 0; step < 20; step++)
        {
            simulation.Submit(new UserPoked());
            simulation.RunTicks(3600);
            await store.SaveAsync(Pet, simulation.CreateSnapshot(), simulation.GetJournalFrom(saved), token);
            saved = simulation.JournalLength;
        }

        var trimmed = await store.TrimJournalAsync(
            Pet,
            new JournalRetention(MaxBytes: long.MaxValue, MaxAge: TimeSpan.FromMinutes(90)),
            token);
        Assert.True(trimmed.SnapshotsRemoved > 0);
        Assert.True(trimmed.EntriesRemoved > 0);

        var newOldest = (await store.LoadOldestAsync(Pet, token))!;
        var newLatest = (await store.LoadLatestAsync(Pet, token))!;
        Assert.True(newLatest.Tick - newOldest.Tick <= TimeSpan.FromMinutes(90).Ticks / SimulationOptions.Desktop.Step.Ticks);
        var newTail = await store.ReadAsync(Pet, newOldest.JournalLength, token).ToListAsync(token);
        Assert.Equal(simulation.ComputeStateHash(), PigeonSimulation.ReplayFrom(newOldest, newTail, newLatest.Tick).ComputeStateHash());
    }

    [Fact]
    public async Task TrimmingBySize_CountsUtf8BytesNotCharacters()
    {
        using var db = new TestDatabase();
        var token = TestContext.Current.CancellationToken;
        var store = await SqlitePetStore.OpenAsync(db.Path, token);
        var simulation = new PigeonSimulation(Seed, SimulationOptions.Desktop);
        long saved = 0;

        for (var i = 0; i < 4; i++)
        {
            simulation.Submit(new UserPoked());
            simulation.RunTicks(100);
            await store.SaveAsync(Pet, simulation.CreateSnapshot(), simulation.GetJournalFrom(saved), token);
            saved = simulation.JournalLength;
        }

        // System.Text.Json экранирует не-ASCII как \uXXXX, поэтому проверяем прямой UTF-8 payload
        // в таблице journal: SQLite length() вернёт символы, а CAST(... AS BLOB) — байты UTF-8.
        using (var connection = SqliteConnections.Open(db.Path))
        using (var update = connection.CreateCommand())
        {
            update.CommandText = "UPDATE journal SET payload = $payload WHERE pet_id = $pet;";
            update.Parameters.AddWithValue("$payload", "desktop/монитор-🐦/панель-задач-длинное-имя");
            update.Parameters.AddWithValue("$pet", Pet.ToString());
            update.ExecuteNonQuery();
        }

        long charEstimate = 0;
        long byteEstimate = 0;
        using (var connection = SqliteConnections.OpenReadOnly(db.Path))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT type, payload FROM journal WHERE pet_id = $pet ORDER BY position;";
            command.Parameters.AddWithValue("$pet", Pet.ToString());
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var type = reader.GetString(0);
                var payload = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                charEstimate += type.Length + payload.Length + 16;
                byteEstimate += System.Text.Encoding.UTF8.GetByteCount(type) + System.Text.Encoding.UTF8.GetByteCount(payload) + 16;
            }
        }

        Assert.True(byteEstimate > charEstimate, $"Ожидали UTF-8 ({byteEstimate}) > символов ({charEstimate}).");
        var threshold = (charEstimate + byteEstimate) / 2;

        var result = await store.TrimJournalAsync(Pet, new JournalRetention(MaxBytes: threshold, MaxAge: TimeSpan.FromDays(365)), token);
        Assert.True(result.EntriesRemoved > 0, "Усечение должно ориентироваться на байты UTF-8, а не число символов.");
    }

    private static readonly string[] Sidecars = ["-wal", "-shm", "-journal"];

    [Fact]
    public void Quarantine_FailureAfterMovingWal_RollsBackAllMovedFiles()
    {
        using var db = new TestDatabase();
        File.WriteAllText(db.Path, "original");
        File.WriteAllText(db.Path + "-wal", "wal");
        File.WriteAllText(db.Path + "-shm", "shm");
        // ОС не может перенести файл поверх каталога, даже если он пуст.
        Directory.CreateDirectory(db.Path + ".corrupt-20261120-080000-shm");

        var staging = db.Path + ".restore";
        File.WriteAllText(staging, "replacement");
        Assert.ThrowsAny<IOException>(() => SqlitePetStore.InstallBackup(db.Path, staging, new FixedClock(Now)));

        Assert.Equal("original", File.ReadAllText(db.Path));
        Assert.Equal("wal", File.ReadAllText(db.Path + "-wal"));
        Assert.Equal("shm", File.ReadAllText(db.Path + "-shm"));
        Assert.Empty(Directory.GetFiles(db.Directory, "*.corrupt-*"));
    }

    [Fact]
    public void Installation_MissingReplacement_ReturnsAllSidecars()
    {
        using var db = new TestDatabase();
        File.WriteAllText(db.Path, "original");
        foreach (var suffix in Sidecars)
        {
            File.WriteAllText(db.Path + suffix, suffix);
        }

        Assert.ThrowsAny<IOException>(() =>
            SqlitePetStore.InstallBackup(db.Path, db.Path + ".missing", new FixedClock(Now)));

        Assert.Equal("original", File.ReadAllText(db.Path));
        foreach (var suffix in Sidecars)
        {
            Assert.Equal(suffix, File.ReadAllText(db.Path + suffix));
        }
    }

    [Fact]
    public void Installation_KeepsOriginalAndEverySidecarTogether()
    {
        using var db = new TestDatabase();
        File.WriteAllText(db.Path, new string('x', 8192));
        foreach (var suffix in Sidecars)
        {
            File.WriteAllText(db.Path + suffix, "isporchennye dannye");
        }

        var staging = db.Path + ".restore";
        File.WriteAllText(staging, "replacement");
        var quarantine = SqlitePetStore.InstallBackup(db.Path, staging, new FixedClock(Now));

        Assert.Equal(db.Path + ".corrupt-20261120-080000", quarantine);
        Assert.Equal("replacement", File.ReadAllText(db.Path));
        Assert.Equal(new string('x', 8192), File.ReadAllText(quarantine));
        foreach (var suffix in Sidecars)
        {
            Assert.False(File.Exists(db.Path + suffix), $"{suffix} не должен остаться рядом с восстановленной базой");
            Assert.True(File.Exists(quarantine + suffix), $"{suffix} испорченной базы отложен вместе с ней");
        }
    }

    [Fact]
    public async Task Restoration_LeavesNoStaleRollbackJournalBesideTheRestoredDatabase()
    {
        using var db = new TestDatabase();
        var store = await SqlitePetStore.OpenAsync(db.Path, TestContext.Current.CancellationToken);
        var simulation = TestDatabase.RunSimulation(Seed, 1200);
        await store.SaveAsync(Pet, simulation.CreateSnapshot(), simulation.Journal, TestContext.Current.CancellationToken);
        var backups = Path.Combine(db.Directory, "backups");
        new SqliteBackupRotator(db.Path, backups).CreateBackup(Now);
        await File.WriteAllTextAsync(db.Path, new string('x', 8192), TestContext.Current.CancellationToken);
        var journal = db.Path + "-journal";
        await File.WriteAllTextAsync(journal, "stale rollback journal", TestContext.Current.CancellationToken);

        // SQLite может сам свернуть невалидный hot-journal при открытии; важнее другое — ни в коем
        // случае он не должен дожить до восстановленной копии и накатить на неё старые страницы.
        var restored = await SqlitePetStore.OpenAsync(db.Path, new StoreOpenOptions(backups), TestContext.Current.CancellationToken);

        Assert.False(File.Exists(journal), "журнал отката испорченной базы не должен оставаться рядом с восстановленной");
        Assert.Equal(simulation.Tick, (await restored.LoadLatestAsync(Pet, TestContext.Current.CancellationToken))!.Tick);
    }

    [Fact]
    public async Task SecondRestorationInOneSecond_QuarantinesUnderAUniqueNameByTheGivenClock()
    {
        using var db = new TestDatabase();
        var backups = Path.Combine(db.Directory, "backups");
        var store = await SqlitePetStore.OpenAsync(db.Path, TestContext.Current.CancellationToken);
        var simulation = TestDatabase.RunSimulation(Seed, 1200);
        await store.SaveAsync(Pet, simulation.CreateSnapshot(), simulation.Journal, TestContext.Current.CancellationToken);
        new SqliteBackupRotator(db.Path, backups).CreateBackup(Now);
        var clock = new FixedClock(Now);

        await File.WriteAllTextAsync(db.Path, new string('x', 8192), TestContext.Current.CancellationToken);
        var first = await SqlitePetStore.OpenAsync(db.Path, new StoreOpenOptions(backups, Clock: clock), TestContext.Current.CancellationToken);
        Assert.Equal(db.Path + ".corrupt-20261120-080000", first.OpenReport.QuarantinedTo);

        // Второй сбой в ту же секунду по тем же часам: имя карантина занято, база не должна потеряться.
        await File.WriteAllTextAsync(db.Path, new string('x', 8192), TestContext.Current.CancellationToken);
        var second = await SqlitePetStore.OpenAsync(db.Path, new StoreOpenOptions(backups, Clock: clock), TestContext.Current.CancellationToken);

        Assert.NotEqual(first.OpenReport.QuarantinedTo, second.OpenReport.QuarantinedTo);
        Assert.StartsWith(db.Path + ".corrupt-20261120-080000", second.OpenReport.QuarantinedTo);
        Assert.True(File.Exists(first.OpenReport.QuarantinedTo), "первый карантин остался цел");
        Assert.True(File.Exists(second.OpenReport.QuarantinedTo), "второй карантин создан");
        Assert.Equal(simulation.Tick, (await second.LoadLatestAsync(Pet, TestContext.Current.CancellationToken))!.Tick);
    }

    /// <summary>Часы, стоящие на заданном моменте: имя карантина предсказуемо в тесте.</summary>
    private sealed class FixedClock(DateTimeOffset instant) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => instant;
    }

    /// <summary>Питомец живёт и сохраняется каждые 1000 тиков, как в продукте.</summary>
    private static async Task<(SqlitePetStore Store, PigeonSimulation Simulation)> LiveAsync(string path, int saves)
    {
        var store = await SqlitePetStore.OpenAsync(path, TestContext.Current.CancellationToken);
        var simulation = new PigeonSimulation(Seed, SimulationOptions.Desktop);
        long saved = 0;
        for (var i = 0; i < saves; i++)
        {
            Advance(simulation);
            await store.SaveAsync(Pet, simulation.CreateSnapshot(), simulation.GetJournalFrom(saved), TestContext.Current.CancellationToken);
            saved = simulation.JournalLength;
        }

        return (store, simulation);
    }

    private static void Advance(PigeonSimulation simulation)
    {
        for (var i = 0; i < 1000; i++)
        {
            if ((simulation.Tick + 1) % 97 == 0)
            {
                simulation.Submit(new UserPoked());
            }

            simulation.RunTicks(1);
        }
    }
}
