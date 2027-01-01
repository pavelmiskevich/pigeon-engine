using Microsoft.Data.Sqlite;
using Pigeon.Core;
using Pigeon.Persistence.Sqlite;
using Pigeon.Simulation;
using Pigeon.Simulation.Persistence;

namespace Pigeon.Persistence.Tests;

/// <summary>Фоновая запись переживает ошибки хранилища и сообщает о них сразу (#51).</summary>
public sealed class BackgroundWriterTests
{
    private const ulong Seed = 0x51UL;
    private static readonly PetId Pet = new(Guid.Parse("51515151-0000-4000-8000-000000000051"));

    [Fact]
    public async Task OneFailedSave_IsReportedAtOnceAndTheNextAttemptSavesEverything()
    {
        using var db = new TestDatabase();
        var store = new FlakyStore(await SqlitePetStore.OpenAsync(db.Path, TestContext.Current.CancellationToken)) { FailNext = 1 };
        var failed = new TaskCompletionSource<PetWriteFailure>(TaskCreationOptions.RunContinuationsAsynchronously);
        var simulation = new PigeonSimulation(Seed, SimulationOptions.Desktop);
        await using var writer = new BackgroundPetWriter(store, Pet, null, (_, _) => Task.CompletedTask);
        writer.Failed += (_, failure) => failed.TrySetResult(failure);

        long enqueued = 0;
        for (var i = 0; i < 5; i++)
        {
            simulation.Submit(new UserPoked());
            simulation.RunTicks(10);
            writer.Enqueue(simulation.CreateSnapshot(), simulation.GetJournalFrom(enqueued));
            enqueued = simulation.JournalLength;
        }

        // Хост узнаёт об ошибке без FlushAsync.
        var failure = await failed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.True(failure.WillRetry);
        Assert.IsType<SqliteException>(failure.Error);

        await writer.FlushAsync();
        Assert.Equal(simulation.Tick, (await store.LoadLatestAsync(Pet, TestContext.Current.CancellationToken))!.Tick);
        Assert.Equal(simulation.JournalLength, await store.GetLengthAsync(Pet, TestContext.Current.CancellationToken));
        Assert.Equal(simulation.JournalLength, writer.ConfirmedLength);
    }

    [Fact]
    public async Task SaveThatCommittedButReportedAnError_IsNotWrittenTwice()
    {
        // Ответ об успехе потерялся: база записала, а писатель получил ошибку. Длина журнала
        // сверяется с базой, и повтор не упирается в «записи уже есть».
        using var db = new TestDatabase();
        var store = new FlakyStore(await SqlitePetStore.OpenAsync(db.Path, TestContext.Current.CancellationToken)) { FailAfterSaving = 1 };
        var simulation = new PigeonSimulation(Seed, SimulationOptions.Desktop);
        await using var writer = new BackgroundPetWriter(store, Pet, null, (_, _) => Task.CompletedTask);

        simulation.Submit(new UserPoked());
        simulation.RunTicks(10);
        writer.Enqueue(simulation.CreateSnapshot(), simulation.Journal);
        try
        {
            // Ошибку или уже удачный повтор — зависит от того, что писатель успел раньше.
            await writer.FlushAsync();
        }
        catch (InvalidOperationException)
        {
        }

        var saved = simulation.JournalLength;
        simulation.Submit(new UserPoked());
        simulation.RunTicks(10);
        writer.Enqueue(simulation.CreateSnapshot(), simulation.GetJournalFrom(saved));
        await writer.FlushAsync();

        Assert.Equal(simulation.JournalLength, await store.GetLengthAsync(Pet, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task FailedSave_IsRetriedWithoutANewSnapshot()
    {
        using var db = new TestDatabase();
        var store = new FlakyStore(await SqlitePetStore.OpenAsync(db.Path, TestContext.Current.CancellationToken)) { FailNext = 2 };
        var simulation = TestDatabase.RunSimulation(Seed, 700);
        var pauses = new List<TimeSpan>();
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.Saved += () => saved.TrySetResult();
        await using var writer = new BackgroundPetWriter(store, Pet, null, (pause, _) => { lock (pauses) { pauses.Add(pause); } return Task.CompletedTask; });

        writer.Enqueue(simulation.CreateSnapshot(), simulation.Journal);

        await saved.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(simulation.Tick, (await store.LoadLatestAsync(Pet, TestContext.Current.CancellationToken))!.Tick);
        lock (pauses)
        {
            Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], pauses);
        }
    }

    [Fact]
    public async Task CorruptedDatabase_StopsTheWriterAndSaysSo()
    {
        using var db = new TestDatabase();
        var store = new FlakyStore(await SqlitePetStore.OpenAsync(db.Path, TestContext.Current.CancellationToken))
        {
            FailNext = int.MaxValue,
            Error = new SqliteException("database disk image is malformed", 11),
        };
        var failures = new List<PetWriteFailure>();
        var simulation = TestDatabase.RunSimulation(Seed, 400);
        var writer = new BackgroundPetWriter(store, Pet, null, (_, _) => Task.CompletedTask);
        writer.Failed += (_, failure) => { lock (failures) { failures.Add(failure); } };

        writer.Enqueue(simulation.CreateSnapshot(), simulation.Journal);

        await Assert.ThrowsAsync<InvalidOperationException>(writer.FlushAsync);
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.DisposeAsync().AsTask());
        lock (failures)
        {
            Assert.False(Assert.Single(failures).WillRetry);
        }

        Assert.Equal(1, store.Attempts);
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(0, 2, 0)]
    [InlineData(long.MaxValue, 2, 2)]
    public async Task FirstSaveOfEachSession_TrimsJournalAndKeepsReplayableTail(long maxBytes, int maxAgeSeconds, int expectedEntries)
    {
        using var db = new TestDatabase();
        var token = TestContext.Current.CancellationToken;
        var store = await SqlitePetStore.OpenAsync(db.Path, token);
        var simulation = new PigeonSimulation(Seed, SimulationOptions.Desktop);
        var options = PetWriterOptions.Default with
        {
            Retention = new JournalRetention(maxBytes, TimeSpan.FromSeconds(maxAgeSeconds)),
            TrimEvery = 3,
        };

        // Каждый запуск длится одну секунду и успевает записать только один снимок (#104).
        for (var i = 0; i < 6; i++)
        {
            await using var writer = new BackgroundPetWriter(store, Pet, options);
            var saved = simulation.JournalLength;
            simulation.Submit(new UserPoked());
            simulation.RunTicks(10);
            writer.Enqueue(simulation.CreateSnapshot(), simulation.GetJournalFrom(saved));
            await writer.FlushAsync();
            Assert.Equal(simulation.JournalLength, writer.ConfirmedLength);
        }

        // По одному входу за секунду. Нулевой предел размера оставляет только последний снимок.
        var oldest = (await store.LoadOldestAsync(Pet, token))!;
        Assert.Equal(simulation.Tick - (10 * expectedEntries), oldest.Tick);
        Assert.Equal(6, await store.GetLengthAsync(Pet, token));
        var tail = await store.ReadAsync(Pet, 0, token).ToListAsync(token);
        Assert.Equal(expectedEntries, tail.Count);
        Assert.Equal(simulation.ComputeStateHash(), PigeonSimulation.ReplayFrom(oldest, tail, simulation.Tick).ComputeStateHash());
    }

    [Fact]
    public async Task FailedFirstTrim_LeavesSaveConfirmedAndRetriesOnSchedule()
    {
        using var db = new TestDatabase();
        var store = await SqlitePetStore.OpenAsync(db.Path, TestContext.Current.CancellationToken);
        var simulation = new PigeonSimulation(Seed, SimulationOptions.Desktop);
        var options = PetWriterOptions.Default with { TrimEvery = 3 };
        var attempts = 0;
        await using var writer = new BackgroundPetWriter(store, Pet, options, Task.Delay,
            _ => ++attempts == 1 ? throw new IOException() : ValueTask.CompletedTask);
        PetWriteFailure? failure = null;
        writer.Failed += (_, error) => failure = error;

        foreach (var expectedAttempts in new[] { 1, 1, 2, 2, 2, 3 })
        {
            var saved = simulation.JournalLength;
            simulation.Submit(new UserPoked());
            simulation.RunTicks(10);
            writer.Enqueue(simulation.CreateSnapshot(), simulation.GetJournalFrom(saved));
            await writer.FlushAsync();
            Assert.Equal(simulation.JournalLength, writer.ConfirmedLength);
            Assert.Equal(expectedAttempts, attempts);
        }

        Assert.NotNull(failure);
        Assert.True(failure.WillRetry);
        Assert.IsType<IOException>(failure.Error);
    }

    [Fact]
    public async Task Journal_IsTrimmedEverySoManySaves()
    {
        using var db = new TestDatabase();
        var store = await SqlitePetStore.OpenAsync(db.Path, TestContext.Current.CancellationToken);
        var simulation = new PigeonSimulation(Seed, SimulationOptions.Desktop);
        var options = PetWriterOptions.Default with { Retention = new JournalRetention(0, TimeSpan.Zero), TrimEvery = 3 };
        await using var writer = new BackgroundPetWriter(store, Pet, options);

        long enqueued = 0;
        for (var i = 0; i < 6; i++)
        {
            simulation.Submit(new UserPoked());
            simulation.RunTicks(10);
            writer.Enqueue(simulation.CreateSnapshot(), simulation.GetJournalFrom(enqueued));
            enqueued = simulation.JournalLength;
            await writer.FlushAsync();
        }

        // После шестого сохранения журнал усечён до последнего снимка, длина та же.
        Assert.Equal("0", TestDatabase.Query(db.Path, "SELECT COUNT(*) FROM journal;"));
        Assert.Equal("1", TestDatabase.Query(db.Path, "SELECT COUNT(*) FROM snapshots;"));
        Assert.Equal(simulation.JournalLength, await store.GetLengthAsync(Pet, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TwoWriters_WithDivergentEvents_SecondGetsConflictAndHistoryStaysConsistent()
    {
        var token = TestContext.Current.CancellationToken;
        using var db = new TestDatabase();
        var store = await SqlitePetStore.OpenAsync(db.Path, token);
        var initial = new PigeonSimulation(Seed, SimulationOptions.Desktop).CreateSnapshot();
        await store.SaveAsync(Pet, initial, [], token);

        var first = PigeonSimulation.Restore(initial);
        var second = PigeonSimulation.Restore(initial);
        first.Submit(new UserPoked());
        first.RunTicks(10);
        second.Submit(new UserPetted());
        second.RunTicks(10);

        await using var writer1 = new BackgroundPetWriter(store, Pet);
        var writer2 = new BackgroundPetWriter(store, Pet);
        var failures = new List<PetWriteFailure>();
        writer2.Failed += (_, failure) => { lock (failures) { failures.Add(failure); } };

        writer1.Enqueue(first.CreateSnapshot(), first.Journal);
        await writer1.FlushAsync();

        writer2.Enqueue(second.CreateSnapshot(), second.Journal);
        await Assert.ThrowsAsync<InvalidOperationException>(writer2.FlushAsync);
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer2.DisposeAsync().AsTask());

        lock (failures)
        {
            Assert.False(Assert.Single(failures).WillRetry);
        }

        var oldest = (await store.LoadOldestAsync(Pet, token))!;
        var latest = (await store.LoadLatestAsync(Pet, token))!;
        var tail = await store.ReadAsync(Pet, oldest.JournalLength, token).ToListAsync(token);

        Assert.Equal(first.ComputeStateHash(), PigeonSimulation.Restore(latest).ComputeStateHash());
        Assert.Equal(PigeonSimulation.Restore(latest).ComputeStateHash(), PigeonSimulation.ReplayFrom(oldest, tail, latest.Tick).ComputeStateHash());
        Assert.IsType<UserPoked>(Assert.Single(tail).Event);
    }

    [Fact]
    public async Task TwoWriters_DivergentEventDuringTransientRetry_FailsBeforeOverwritingSnapshot()
    {
        var token = TestContext.Current.CancellationToken;
        using var db = new TestDatabase();
        var store = await SqlitePetStore.OpenAsync(db.Path, token);
        var initial = new PigeonSimulation(Seed, SimulationOptions.Desktop).CreateSnapshot();
        await store.SaveAsync(Pet, initial, [], token);

        var first = PigeonSimulation.Restore(initial);
        var second = PigeonSimulation.Restore(initial);
        first.Submit(new UserPoked());
        first.RunTicks(10);
        second.Submit(new UserPetted());
        second.RunTicks(10);

        var store2 = new FlakyStore(store) { FailNext = 1 };
        var retryGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstFailed = new TaskCompletionSource<PetWriteFailure>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource<PetWriteFailure>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var writer1 = new BackgroundPetWriter(store, Pet);
        var writer2 = new BackgroundPetWriter(store2, Pet, null, async (_, ct) =>
        {
            try
            {
                await retryGate.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        });
        writer2.Failed += (_, failure) =>
        {
            if (failure.WillRetry)
            {
                firstFailed.TrySetResult(failure);
            }
            else
            {
                stopped.TrySetResult(failure);
            }
        };

        writer2.Enqueue(second.CreateSnapshot(), second.Journal);
        Assert.True((await firstFailed.Task.WaitAsync(TimeSpan.FromSeconds(10), token)).WillRetry);

        writer1.Enqueue(first.CreateSnapshot(), first.Journal);
        await writer1.FlushAsync();

        retryGate.TrySetResult();
        var conflict = await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        Assert.False(conflict.WillRetry);

        await Assert.ThrowsAsync<InvalidOperationException>(writer2.FlushAsync);
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer2.DisposeAsync().AsTask());

        var oldest = (await store.LoadOldestAsync(Pet, token))!;
        var latest = (await store.LoadLatestAsync(Pet, token))!;
        var tail = await store.ReadAsync(Pet, oldest.JournalLength, token).ToListAsync(token);

        Assert.Equal(first.ComputeStateHash(), PigeonSimulation.Restore(latest).ComputeStateHash());
        Assert.Equal(PigeonSimulation.Restore(latest).ComputeStateHash(), PigeonSimulation.ReplayFrom(oldest, tail, latest.Tick).ComputeStateHash());
        Assert.IsType<UserPoked>(Assert.Single(tail).Event);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(0, true)]
    public async Task TwoWriters_StaleSnapshotCannotReplacePendingInput(int ticks, bool startWriterAfterSave)
    {
        var token = TestContext.Current.CancellationToken;
        using var db = new TestDatabase();
        var store = await SqlitePetStore.OpenAsync(db.Path, token);
        var initial = new PigeonSimulation(Seed, SimulationOptions.Desktop).CreateSnapshot();
        await store.SaveAsync(Pet, initial, [], token);
        await using var writer1 = new BackgroundPetWriter(store, Pet);
        var (loaded, version) = store.LoadLatestWithVersion(Pet, token);
        var writer2 = startWriterAfterSave ? null : new BackgroundPetWriter(store, Pet);
        var first = PigeonSimulation.Restore(initial);
        var second = PigeonSimulation.Restore(loaded!);
        first.Submit(new UserPoked());
        second.Submit(new UserPetted());
        second.RunTicks(ticks);

        writer1.Enqueue(first.CreateSnapshot(), first.Journal);
        await writer1.FlushAsync();
        // Другой процесс мог сохранить снимок между чтением сессии и запуском её писателя.
        writer2 ??= new BackgroundPetWriter(store, Pet, snapshotVersion: version);
        writer2.Enqueue(second.CreateSnapshot(), second.Journal);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(writer2.FlushAsync);
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer2.DisposeAsync().AsTask());

        Assert.Contains("Конфликт истории", error.InnerException!.Message, StringComparison.Ordinal);
        var latest = (await store.LoadLatestAsync(Pet, token))!;
        Assert.IsType<UserPoked>(Assert.Single(latest.Pending).Event);
        Assert.Equal(0, await store.GetLengthAsync(Pet, token));
    }

    [Fact]
    public async Task Writer_AllowsIdenticalSnapshotAndFurtherInputOnSameTick()
    {
        var token = TestContext.Current.CancellationToken;
        using var db = new TestDatabase();
        var store = await SqlitePetStore.OpenAsync(db.Path, token);
        var simulation = new PigeonSimulation(Seed, SimulationOptions.Desktop);
        await using var writer1 = new BackgroundPetWriter(store, Pet);
        await using var writer2 = new BackgroundPetWriter(store, Pet);
        simulation.Submit(new UserPoked());
        var snapshot = simulation.CreateSnapshot();
        writer1.Enqueue(snapshot, []);
        await writer1.FlushAsync();
        writer2.Enqueue(snapshot, []);
        await writer2.FlushAsync();
        Assert.Equal("1", TestDatabase.Query(db.Path, "SELECT COUNT(*) FROM snapshots;"));

        simulation.Submit(new UserPetted());
        writer2.Enqueue(simulation.CreateSnapshot(), []);
        await writer2.FlushAsync();
        var latest = (await store.LoadLatestAsync(Pet, token))!;
        Assert.Collection(latest.Pending,
            input => Assert.IsType<UserPoked>(input.Event),
            input => Assert.IsType<UserPetted>(input.Event));
    }

    [Fact]
    public async Task TwoWriters_WithNoNewEvents_OlderTickDoesNotOverwriteNewerSnapshot()
    {
        var token = TestContext.Current.CancellationToken;
        using var db = new TestDatabase();
        var store = await SqlitePetStore.OpenAsync(db.Path, token);
        var initial = new PigeonSimulation(Seed, SimulationOptions.Desktop).CreateSnapshot();
        await store.SaveAsync(Pet, initial, [], token);

        var first = PigeonSimulation.Restore(initial);
        var second = PigeonSimulation.Restore(initial);
        first.RunTicks(50);
        second.RunTicks(10);

        await using var writer1 = new BackgroundPetWriter(store, Pet);
        var writer2 = new BackgroundPetWriter(store, Pet);
        var failures = new List<PetWriteFailure>();
        writer2.Failed += (_, failure) => { lock (failures) { failures.Add(failure); } };

        writer1.Enqueue(first.CreateSnapshot(), []);
        await writer1.FlushAsync();

        writer2.Enqueue(second.CreateSnapshot(), []);
        await Assert.ThrowsAsync<InvalidOperationException>(writer2.FlushAsync);
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer2.DisposeAsync().AsTask());

        lock (failures)
        {
            Assert.False(Assert.Single(failures).WillRetry);
        }

        var latest = (await store.LoadLatestAsync(Pet, token))!;
        Assert.Equal(first.Tick, latest.Tick);
        Assert.Equal(first.ComputeStateHash(), PigeonSimulation.Restore(latest).ComputeStateHash());
    }

    /// <summary>Хранилище, которое отказывает заданное число раз.</summary>
    private sealed class FlakyStore(SqlitePetStore inner) : IWriterStore
    {
        public int FailNext { get; set; }

        public int FailAfterSaving { get; set; }

        public Exception Error { get; init; } = new SqliteException("disk I/O error", 10, 3850);

        public int Attempts { get; private set; }

        public event Action? Saved;

        public ValueTask<SimulationSnapshot?> LoadLatestAsync(PetId petId, CancellationToken cancellationToken) =>
            inner.LoadLatestAsync(petId, cancellationToken);

        public long LatestVersion(PetId petId) => ((IWriterStore)inner).LatestVersion(petId);

        public long Save(PetId petId, SimulationSnapshot snapshot, IReadOnlyList<JournalEntry> newJournalEntries,
            long expectedVersion, SimulationSnapshot? previousAttempt, CancellationToken cancellationToken)
        {
            Attempts++;
            if (FailNext > 0)
            {
                FailNext--;
                throw Error;
            }

            var version = ((IWriterStore)inner).Save(petId, snapshot, newJournalEntries, expectedVersion, previousAttempt, cancellationToken);
            if (FailAfterSaving > 0)
            {
                FailAfterSaving--;
                throw Error;
            }

            Saved?.Invoke();
            return version;
        }

        public ValueTask<long> GetLengthAsync(PetId petId, CancellationToken cancellationToken) => inner.GetLengthAsync(petId, cancellationToken);

        public ValueTask AppendAsync(PetId petId, long firstPosition, IReadOnlyList<JournalEntry> entries, CancellationToken cancellationToken) =>
            inner.AppendAsync(petId, firstPosition, entries, cancellationToken);

        public IAsyncEnumerable<JournalEntry> ReadAsync(PetId petId, long fromPosition, CancellationToken cancellationToken) =>
            inner.ReadAsync(petId, fromPosition, cancellationToken);
    }
}
