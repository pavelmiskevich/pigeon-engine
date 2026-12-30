using Pigeon.Core;
using Pigeon.Persistence.Sqlite;

namespace Pigeon.Persistence.Tests;

public sealed class SchemaMigratorTests
{
    private static readonly PetId FixturePet = new(Guid.Parse("6f1c2a5e-0b7d-4c1e-9a3b-2d4e6f8a0c11"));

    [Fact]
    public async Task EmptyDatabase_IsMigratedToTheLatestVersionInWalMode()
    {
        using var db = new TestDatabase();
        var migrator = new SqliteSchemaMigrator(db.Path);

        await migrator.MigrateAsync(TestContext.Current.CancellationToken);

        Assert.Equal(SqliteSchemaMigrator.LatestVersion, await migrator.GetVersionAsync(TestContext.Current.CancellationToken));
        Assert.Equal("wal", TestDatabase.Query(db.Path, "PRAGMA journal_mode;"));
        Assert.Equal("1", TestDatabase.Query(db.Path, "SELECT COUNT(*) FROM pragma_table_info('snapshots') WHERE name = 'journal_length';"));
    }

    [Fact]
    public async Task VersionOneFixture_IsMigratedWithoutLosingData()
    {
        using var db = new TestDatabase();
        TestDatabase.CreateFromFixture(db.Path, "schema-v1.sql");

        var store = await SqlitePetStore.OpenAsync(db.Path, TestContext.Current.CancellationToken);

        Assert.Equal(SqliteSchemaMigrator.LatestVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
            TestDatabase.Query(db.Path, "PRAGMA user_version;"));
        Assert.Equal("0,2", TestDatabase.Query(db.Path, "SELECT group_concat(journal_length) FROM (SELECT journal_length FROM snapshots ORDER BY id);"));
        Assert.Equal(2, await store.GetLengthAsync(FixturePet, TestContext.Current.CancellationToken));

        var latest = await store.LoadLatestAsync(FixturePet, TestContext.Current.CancellationToken);
        Assert.NotNull(latest);
        Assert.Equal(30, latest.Tick);
        Assert.Equal(TimeSpan.FromMilliseconds(50), latest.Accumulated);
        Assert.Equal(30, Simulation.PigeonSimulation.Restore(latest).Tick);
    }

    [Fact]
    public async Task Migration_IsIdempotent()
    {
        using var db = new TestDatabase();
        var migrator = new SqliteSchemaMigrator(db.Path);

        await migrator.MigrateAsync(TestContext.Current.CancellationToken);
        await migrator.MigrateAsync(TestContext.Current.CancellationToken);

        Assert.Equal(SqliteSchemaMigrator.LatestVersion, await migrator.GetVersionAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DatabaseFromANewerVersion_IsRefused()
    {
        using var db = new TestDatabase();
        TestDatabase.Query(db.Path, $"PRAGMA user_version = {SqliteSchemaMigrator.LatestVersion + 1};");

        await Assert.ThrowsAsync<NotSupportedException>(
            () => new SqliteSchemaMigrator(db.Path).MigrateAsync(TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task NegativeUserVersion_IsRejectedWithInvalidDataException()
    {
        using var db = new TestDatabase();
        TestDatabase.Query(db.Path, "PRAGMA user_version = -1;");

        await Assert.ThrowsAsync<InvalidDataException>(
            () => new SqliteSchemaMigrator(db.Path).MigrateAsync(TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task GetVersion_OnMissingFile_ReturnsZeroWithoutCreatingFile()
    {
        using var db = new TestDatabase();
        var missing = Path.Combine(db.Directory, "does-not-exist.db");

        var version = await new SqliteSchemaMigrator(missing).GetVersionAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, version);
        Assert.False(File.Exists(missing));
        Assert.False(File.Exists(missing + "-wal"));
        Assert.False(File.Exists(missing + "-shm"));
    }

    [Fact]
    public void ExpectedColumns_CoverEverySupportedVersion() =>
        Assert.Equal(
            Enumerable.Range(1, SqliteSchemaMigrator.LatestVersion).ToList(),
            SqliteSchemaMigrator.ExpectedColumns.Keys.Order().ToList());

    [Fact]
    public void ExpectedColumns_MatchTheVersionOneFixture()
    {
        using var db = new TestDatabase();
        TestDatabase.CreateFromFixture(db.Path, "schema-v1.sql");

        AssertStructureMatches(db.Path, 1);
    }

    [Fact]
    public void ExpectedColumns_MatchEveryMigrationStep()
    {
        using var db = new TestDatabase();
        var version = 0;
        foreach (var migration in SqliteSchemaMigrator.Migrations)
        {
            TestDatabase.Execute(db.Path, migration);
            AssertStructureMatches(db.Path, ++version);
        }
    }

    [Fact]
    public async Task ExpectedColumns_MatchTheStructureAfterMigratingToTheLatestVersion()
    {
        using var db = new TestDatabase();
        TestDatabase.CreateFromFixture(db.Path, "schema-v1.sql");
        await new SqliteSchemaMigrator(db.Path).MigrateAsync(TestContext.Current.CancellationToken);

        AssertStructureMatches(db.Path, SqliteSchemaMigrator.LatestVersion);
    }

    /// <summary>
    /// Таблицы и столбцы базы на диске — ровно те, что обещаны для версии: проверка пригодности
    /// резервных копий опирается на этот словарь, и он не имеет права разойтись с миграциями (#95).
    /// </summary>
    private static void AssertStructureMatches(string path, int version)
    {
        using var connection = SqliteConnections.OpenReadOnly(path);
        var expected = SqliteSchemaMigrator.ExpectedColumns[version];
        var tables = SqliteConnections.Strings(connection, "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';").Order().ToList();

        Assert.Equal(expected.Keys.Order().ToList(), tables);
        foreach (var table in tables)
        {
            var columns = SqliteConnections.Strings(connection, "SELECT name FROM pragma_table_info($table);", "$table", table).Order().ToList();
            Assert.Equal(expected[table].Order().ToList(), columns);
        }
    }
}
