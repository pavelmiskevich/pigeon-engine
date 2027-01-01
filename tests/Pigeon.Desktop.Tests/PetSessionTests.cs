using Microsoft.Data.Sqlite;
using Pigeon.Core;
using Pigeon.Desktop;
using Pigeon.Persistence.Sqlite;
using Pigeon.Simulation;
using Pigeon.World.Abstractions;

namespace Pigeon.Desktop.Tests;

/// <summary>Голубь в хранилище хоста (#33): рождение, перезапуск, авария, порча базы.</summary>
public sealed class PetSessionTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 26, 9, 0, 0, TimeSpan.Zero);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "pigeon-session-" + Guid.NewGuid().ToString("N"));
    private readonly ManualClock _clock = new(Start);
    private readonly HostLog _log;

    public PetSessionTests() => _log = new HostLog(Path.Combine(_directory, "logs"));

    private string Data => Path.Combine(_directory, "data");

    public void Dispose()
    {
        _log.Dispose();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Временный каталог; если файл ещё занят, его уберёт система.
        }
    }

    [Fact]
    public async Task Rename_PreservesIdentityAndRejectsInvalidInput()
    {
        var first = await Open();
        var original = first.Identity;
        Assert.Throws<ArgumentException>(() => first.Rename("  "));
        Assert.Throws<ArgumentException>(() => first.Rename(new string('а', PetIdentity.MaxNameLength + 1)));
        Assert.Equal(original, first.Identity);
        first.Rename("  Сизый  ");
        await first.CloseAsync(saveFinal: true);

        var second = await Open();
        Assert.Equal(original with { Name = "Сизый" }, second.Identity);
        await second.CloseAsync(saveFinal: false);
    }

    [Fact]
    public async Task RenamePet_ThrowsWhenStoredNameChangedConcurrently()
    {
        var session = await Open();
        var original = session.Identity;
        var databasePath = session.DatabasePath;
        await session.CloseAsync(saveFinal: false);

        var store = await SqlitePetStore.OpenAsync(databasePath, TestContext.Current.CancellationToken);
        _ = store.RenamePet(original, "Другое");
        Assert.Throws<InvalidOperationException>(() => store.RenamePet(original, "Конфликт"));
    }

    [Fact]
    public async Task FirstStart_BirthsAPet_AndTheNextStartFindsIt()
    {
        var first = await Open();
        var identity = first.Identity;
        await first.CloseAsync(saveFinal: true);

        var second = await Open();

        Assert.Null(first.Absence);
        Assert.Equal(PetSession.DefaultName, identity.Name);
        Assert.Equal(Start, identity.BornAt);
        Assert.Equal(identity, second.Identity);
        Assert.Equal(identity.Seed, second.Simulation.Seed);
        Assert.Contains("INFO Родился новый голубь.", Logged(), StringComparison.Ordinal);
        await second.CloseAsync(saveFinal: false);
    }

    [Fact]
    public async Task Restart_ContinuesTheSameLife_AndCountsTheAbsence()
    {
        var first = await Open();
        Live(first.Simulation, ticks: 700);
        var tick = first.Simulation.Tick;
        var hash = first.Simulation.ComputeStateHash();
        await first.CloseAsync(saveFinal: true);

        _clock.Now = _clock.Now.AddHours(3);
        var second = await Open();

        Assert.Equal(tick, second.Simulation.Tick);
        Assert.Equal(hash, second.Simulation.ComputeStateHash());
        Assert.Equal(TimeSpan.FromHours(3), second.Absence);
        var absence = Assert.IsType<AbsenceEnded>(Assert.Single(second.Simulation.CreateSnapshot().Pending).Event);
        Assert.Equal(TimeSpan.FromHours(3), absence.Duration);
        Assert.Contains("приложение не работало 180 мин.", Logged(), StringComparison.Ordinal);
        await second.CloseAsync(saveFinal: false);
    }

    [Fact]
    public async Task Crash_LosesNoMoreThanTheTimeSinceTheLastPeriodicSave()
    {
        var session = await Open();
        Live(session.Simulation, ticks: 300);
        session.Tick(); // минута ещё не прошла — не сохраняет
        _clock.Now = _clock.Now.AddSeconds(61);
        session.Tick();
        var savedTick = session.Simulation.Tick;
        await session.FlushAsync();
        Live(session.Simulation, ticks: 400);

        // Авария: последнего сохранения при выходе нет.
        await session.CloseAsync(saveFinal: false);
        var after = await Open();

        Assert.Equal(savedTick, after.Simulation.Tick);
        await after.CloseAsync(saveFinal: false);
    }

    [Fact]
    public async Task ConfirmedJournal_IsForgottenInMemory()
    {
        var session = await Open();
        Live(session.Simulation, ticks: 700);
        Assert.NotEmpty(session.Simulation.Journal);

        session.SaveNow();
        await session.FlushAsync();
        session.Tick();

        Assert.Empty(session.Simulation.Journal);
        Assert.Equal(session.Simulation.JournalLength, session.Simulation.JournalOffset);
        await session.CloseAsync(saveFinal: true);
    }

    [Fact]
    public async Task CorruptedDatabase_IsRestoredFromTheDailyBackup()
    {
        var first = await Open();
        var identity = first.Identity;
        await first.CloseAsync(saveFinal: true);
        Assert.Contains("Сделана суточная резервная копия базы.", Logged(), StringComparison.Ordinal);

        var database = Path.Combine(Data, PetSession.DatabaseName);
        foreach (var sidecar in new[] { "-wal", "-shm" })
        {
            File.Delete(database + sidecar);
        }

        await File.WriteAllBytesAsync(database, [.. Enumerable.Repeat((byte)0x5A, 8192)], TestContext.Current.CancellationToken);

        var restored = await Open();

        Assert.Equal(identity, restored.Identity);
        Assert.Contains("восстановлена из резервной копии", Logged(), StringComparison.Ordinal);
        await restored.CloseAsync(saveFinal: false);
    }

    [Fact]
    public async Task NewLifeEvent_IsLogged_AndSavedAtOnce()
    {
        var session = await Open();
        session.Simulation.Submit(new UserPoked());
        session.Simulation.RunTicks(1);

        session.Tick(); // минута не прошла: сохраняет только новая запись хроники
        await session.FlushAsync();
        await session.CloseAsync(saveFinal: false); // авария
        var after = await Open();

        Assert.Contains("INFO В хронике: впервые встретил внимание человека.", Logged(), StringComparison.Ordinal);
        Assert.Contains(after.Simulation.LifeStory, e => e.Kind == LifeEventKind.FirstInteraction);
        await after.CloseAsync(saveFinal: false);
    }

    [Fact]
    public async Task RestoredStory_IsNotLoggedAgain()
    {
        var first = await Open();
        first.Simulation.Submit(new UserPoked());
        first.Simulation.RunTicks(1);
        first.Tick();
        await first.CloseAsync(saveFinal: true);

        var second = await Open();
        second.Simulation.RunTicks(10);
        second.Tick();
        await second.CloseAsync(saveFinal: true);

        Assert.Equal(1, CountOf(Logged(), "В хронике:"));
        Assert.DoesNotContain("В хронике: родился.", Logged(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task LifeEventLines_HaveNoPlaceKeys()
    {
        var session = await Open();
        var simulation = session.Simulation;
        simulation.Pigeon.LifeStory.Record(LifeEventKind.FirstVisitToMonitor, new PlaceKey(@"desktop/\.\DISPLAY2"), simulation.Tick, simulation.LifeSeconds);

        session.Tick();
        await session.CloseAsync(saveFinal: false);

        var logged = Logged();
        Assert.Contains("INFO В хронике: впервые побывал на этом мониторе.", logged, StringComparison.Ordinal);
        Assert.DoesNotContain("desktop/", logged, StringComparison.Ordinal);
        Assert.DoesNotContain("DISPLAY2", logged, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryLifeEventKind_HasAPhrase()
    {
        var phrases = Enum.GetValues<LifeEventKind>().Select(PetSession.Phrase).ToList();

        Assert.DoesNotContain("новое событие", phrases);
        Assert.Equal(phrases.Count, phrases.Distinct().Count());
    }

    [Fact]
    public async Task ClosingTwice_DoesNothing()
    {
        var session = await Open();

        await session.CloseAsync(saveFinal: true);
        await session.CloseAsync(saveFinal: true);

        Assert.Throws<ObjectDisposedException>(session.Tick);
    }

    [Fact]
    public async Task VersionOneDatabase_RecoversExistingPetInsteadOfBirthingANewOne()
    {
        var petId = new PetId(Guid.Parse("6f1c2a5e-0b7d-4c1e-9a3b-2d4e6f8a0c11"));
        SeedDatabase("""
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
            INSERT INTO journal (pet_id, position, tick, type) VALUES
                ('6f1c2a5e-0b7d-4c1e-9a3b-2d4e6f8a0c11', 0, 12, 'user-poked'),
                ('6f1c2a5e-0b7d-4c1e-9a3b-2d4e6f8a0c11', 1, 25, 'user-poked');
            INSERT INTO snapshots (pet_id, tick, format_version, payload) VALUES
                ('6f1c2a5e-0b7d-4c1e-9a3b-2d4e6f8a0c11', 10, 1,
                 '{"formatVersion":1,"seed":1,"stepTicks":1000000,"maxTicksPerAdvance":50,"decisionIntervalTicks":10,"tick":10,"accumulatedTicks":0,"fatigue":0.02,"intent":0,"intentStartedTick":0,"randomStreams":[{"name":"ai.decision","state":1234567890123,"increment":4242424243}],"journalLength":0,"pending":[]}'),
                ('6f1c2a5e-0b7d-4c1e-9a3b-2d4e6f8a0c11', 30, 1,
                 '{"formatVersion":1,"seed":1,"stepTicks":1000000,"maxTicksPerAdvance":50,"decisionIntervalTicks":10,"tick":30,"accumulatedTicks":500000,"fatigue":0.16,"intent":0,"intentStartedTick":0,"randomStreams":[{"name":"ai.decision","state":9876543210987,"increment":4242424243}],"journalLength":2,"pending":[]}');
            PRAGMA user_version = 1;
            """);

        var first = await Open();
        Assert.Equal(petId, first.Identity.Id);
        Assert.Equal(1UL, first.Identity.Seed);
        Assert.Equal(PetSession.DefaultName, first.Identity.Name);
        Assert.Equal(PlumageVariant.Black, first.Identity.Plumage);
        Assert.Equal(Start, first.Identity.BornAt);
        Assert.Equal(30, first.Simulation.Tick);
        Assert.Null(first.Absence);
        Assert.DoesNotContain("Родился новый голубь.", Logged(), StringComparison.Ordinal);
        Assert.Contains("Голубь восстановлен: тик 30.", Logged(), StringComparison.Ordinal);
        await first.CloseAsync(saveFinal: true);

        _clock.Now = _clock.Now.AddHours(1);
        var second = await Open();
        Assert.Equal(petId, second.Identity.Id);
        Assert.Equal(30, second.Simulation.Tick);
        Assert.Equal(TimeSpan.FromHours(1), second.Absence);
        await second.CloseAsync(saveFinal: false);
    }

    [Fact]
    public async Task VersionThreeDatabase_RecoversHighBitSeedAndActiveIntentPlace()
    {
        const ulong seed = ulong.MaxValue - 7;
        var petId = new PetId(Guid.Parse("11111111-2222-3333-4444-555555555555"));
        var payload = $$"""
            {"formatVersion":3,"seed":{{seed}},"stepTicks":1000000,"maxTicksPerAdvance":50,"decisionIntervalTicks":30,"tick":1500,
            "accumulatedTicks":0,"fatigue":0.07,"intent":9,"intentStartedTick":891,"randomStreams":[
            {"name":"ai.decision","state":17593936112754293765,"increment":3817855922996920113},
            {"name":"pigeon.personality","state":12252045893537163445,"increment":17332533355682889279}],
            "journalLength":0,"pending":[],"personality":{"curiosity":46,"playfulness":40,"sociability":28,
            "boldness":84,"calmness":51,"independence":55,"energy":32},"boredom":0.12,"attention":0.03,
            "mood":{"valence":0.036,"arousal":0.397,"stress":0},"intentTarget":2,"intentEndsTick":1565,
            "cooldowns":[],"affordances":[{"id":1,"placeKey":"desktop/laptop/taskbar","kind":0,
            "attractiveness":0.5,"risk":0,"travelCostTicks":50000000},{"id":2,"placeKey":"desktop/external",
            "kind":8,"attractiveness":0.6,"risk":0.1,"travelCostTicks":300000000}]}
            """;

        SeedDatabase(
            $"""
            CREATE TABLE snapshots (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                pet_id TEXT NOT NULL,
                tick INTEGER NOT NULL,
                format_version INTEGER NOT NULL,
                payload TEXT NOT NULL,
                journal_length INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE journal (
                pet_id TEXT NOT NULL,
                position INTEGER NOT NULL,
                tick INTEGER NOT NULL,
                type TEXT NOT NULL,
                payload TEXT NULL,
                PRIMARY KEY (pet_id, position)
            ) WITHOUT ROWID;
            CREATE INDEX ix_snapshots_pet ON snapshots (pet_id, id);
            INSERT INTO snapshots (pet_id, tick, format_version, payload, journal_length)
            VALUES ('{petId}', 1500, 3, '{payload}', 0);
            PRAGMA user_version = 3;
            """);

        var first = await Open();
        Assert.Equal(petId, first.Identity.Id);
        Assert.Equal(seed, first.Identity.Seed);
        Assert.Equal(new PlaceKey("desktop/external"), first.Simulation.Pigeon.IntentPlace);
        await first.CloseAsync(saveFinal: true);

        var second = await Open();
        Assert.Equal(petId, second.Identity.Id);
        Assert.Equal(seed, second.Identity.Seed);
        Assert.Equal(new PlaceKey("desktop/external"), second.Simulation.Pigeon.IntentPlace);
        await second.CloseAsync(saveFinal: false);
    }

    [Fact]
    public async Task MigratedV4DatabaseWithEmptyPets_RecoversAllPetsOldestFirst()
    {
        var petA = new PetId(Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001"));
        var petB = new PetId(Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002"));
        var snapA = new PigeonSimulation(101, SimulationOptions.Desktop).CreateSnapshot();
        var snapB = new PigeonSimulation(202, SimulationOptions.Desktop).CreateSnapshot();
        var jsonA = Pigeon.Persistence.Sqlite.Serialization.SnapshotSerializer.Serialize(snapA).Replace("'", "''", StringComparison.Ordinal);
        var jsonB = Pigeon.Persistence.Sqlite.Serialization.SnapshotSerializer.Serialize(snapB).Replace("'", "''", StringComparison.Ordinal);

        SeedDatabase(
            $"""
            CREATE TABLE snapshots (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                pet_id TEXT NOT NULL,
                tick INTEGER NOT NULL,
                format_version INTEGER NOT NULL,
                payload TEXT NOT NULL,
                journal_length INTEGER NOT NULL DEFAULT 0,
                saved_at TEXT NULL
            );
            CREATE TABLE journal (
                pet_id TEXT NOT NULL,
                position INTEGER NOT NULL,
                tick INTEGER NOT NULL,
                type TEXT NOT NULL,
                payload TEXT NULL,
                PRIMARY KEY (pet_id, position)
            ) WITHOUT ROWID;
            CREATE TABLE pets (
                id TEXT NOT NULL PRIMARY KEY,
                name TEXT NOT NULL,
                born_at TEXT NOT NULL,
                seed INTEGER NOT NULL,
                plumage INTEGER NOT NULL,
                schema_version INTEGER NOT NULL
            ) WITHOUT ROWID;
            CREATE INDEX ix_snapshots_pet ON snapshots (pet_id, id);
            INSERT INTO snapshots (pet_id, tick, format_version, payload, journal_length) VALUES
                ('{petA}', 0, 4, '{jsonA}', 0),
                ('{petB}', 0, 4, '{jsonB}', 0),
                ('{petA}', 0, 4, '{jsonA}', 0);
            PRAGMA user_version = 4;
            """);

        var session = await Open();
        Assert.Equal(petA, session.Identity.Id);
        Assert.Equal(101UL, session.Identity.Seed);
        Assert.Contains("В базе 2 питомцев; живёт старший.", Logged(), StringComparison.Ordinal);
        await session.CloseAsync(saveFinal: false);

        var store = await SqlitePetStore.OpenAsync(Path.Combine(Data, PetSession.DatabaseName), TestContext.Current.CancellationToken);
        var pets = await store.LoadPetsAsync(TestContext.Current.CancellationToken);
        Assert.Equal([petA, petB], pets.Select(p => p.Id));
    }

    [Fact]
    public async Task RecoveryFailsOnSecondPet_RollsBackAndRetriesAllPetsOnReopen()
    {
        Directory.CreateDirectory(Data);
        var token = TestContext.Current.CancellationToken;
        var store = await SqlitePetStore.OpenAsync(Path.Combine(Data, PetSession.DatabaseName), token);
        var first = new PetId(Guid.NewGuid());
        var second = new PetId(Guid.NewGuid());
        await store.SaveAsync(first, new PigeonSimulation(101, SimulationOptions.Desktop).CreateSnapshot(), [], token);
        await store.SaveAsync(second, new PigeonSimulation(202, SimulationOptions.Desktop).CreateSnapshot(), [], token);
        SeedDatabase("""
            CREATE TRIGGER stop_recovery BEFORE INSERT ON pets WHEN EXISTS (SELECT 1 FROM pets)
            BEGIN SELECT RAISE(ABORT, 'stop recovery'); END;
            """);

        var error = await Assert.ThrowsAsync<SqliteException>(Open);
        Assert.Contains("stop recovery", error.Message, StringComparison.Ordinal);
        Assert.Empty(await store.LoadPetsAsync(token));

        SeedDatabase("DROP TRIGGER stop_recovery;");
        var session = await Open();
        await session.CloseAsync(saveFinal: false);
        Assert.Equal(first, session.Identity.Id);
        var pets = await store.LoadPetsAsync(token);
        Assert.Equal([(first, 101UL), (second, 202UL)], pets.Select(p => (p.Id, p.Seed)));
    }

    private void SeedDatabase(string sql)
    {
        Directory.CreateDirectory(Data);
        var dbPath = Path.Combine(Data, PetSession.DatabaseName);
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
        SqliteConnection.ClearPool(connection);
    }

    private Task<PetSession> Open() => PetSession.OpenAsync(Data, _log, _clock, cancellationToken: TestContext.Current.CancellationToken);

    /// <summary>Голубь живёт: время идёт, иногда его тычут — в журнале появляются записи.</summary>
    private static void Live(PigeonSimulation simulation, int ticks)
    {
        for (var i = 0; i < ticks; i++)
        {
            if ((simulation.Tick + 1) % 250 == 0)
            {
                simulation.Submit(new UserPoked());
            }

            simulation.RunTicks(1);
        }
    }

    private string Logged() => string.Concat(_log.ListFiles().Select(HostLogTests.ReadShared));

    private static int CountOf(string text, string fragment)
    {
        var count = 0;
        for (var at = text.IndexOf(fragment, StringComparison.Ordinal); at >= 0; at = text.IndexOf(fragment, at + fragment.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}

/// <summary>Настенные часы, которые идут только по команде теста.</summary>
internal sealed class ManualClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}
