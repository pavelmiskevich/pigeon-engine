using System.IO.Compression;
using System.Text.Json;
using Pigeon.Core;
using Pigeon.Persistence.Sqlite;
using Pigeon.Persistence.Sqlite.Serialization;
using Pigeon.Simulation;

namespace Pigeon.Persistence.Tests;

/// <summary>
/// Файл <c>.pigeon</c>: карточка питомца переезжает вместе со снимком (формат 2, #101),
/// архивы формата 1 без карточки отклоняются явно.
/// </summary>
public sealed class PigeonArchiveTests
{
    private static readonly PetId Pet = new(Guid.Parse("9d3f5b71-2a4c-4e6b-8d0f-1b3d5f7a9c22"));

    /// <summary>Карточка с заданными именем и моментом рождения: их и сверяем целиком.</summary>
    private static PetIdentity Card(ulong seed) => PetIdentity.Create(
        Pet,
        "Сизарь",
        new DateTimeOffset(2026, 11, 26, 9, 30, 15, 123, TimeSpan.Zero),
        seed,
        PlumageVariant.Black);

    [Fact]
    public void ExportedPet_ImportsAndContinuesExactlyTheSame()
    {
        var original = TestDatabase.RunSimulation(0x5EED_00A1UL, 3_000);
        var snapshot = original.CreateSnapshot();
        var card = Card(snapshot.Seed);
        JournalEntry[] tail = [new(snapshot.Tick + 5, new UserPoked())];
        using var file = new MemoryStream();

        PigeonArchive.Export(file, new PigeonArchiveContent(card, snapshot, tail));
        file.Position = 0;
        var imported = PigeonArchive.Import(file);

        Assert.Equal(card, imported.Identity);
        Assert.Equal(tail, imported.JournalTail);
        var restored = PigeonSimulation.Restore(imported.Snapshot);
        original.RunTicks(2_000);
        restored.RunTicks(2_000);
        Assert.Equal(original.ComputeStateHash(), restored.ComputeStateHash());
    }

    [Fact]
    public async Task TransferToAnEmptyStore_RestoresTheWholeCard()
    {
        var simulation = TestDatabase.RunSimulation(0x5EED_00B2UL, 1_000);
        var snapshot = simulation.CreateSnapshot();
        var card = Card(snapshot.Seed);
        using var file = new MemoryStream();

        PigeonArchive.Export(file, new PigeonArchiveContent(card, snapshot, []));
        file.Position = 0;
        var imported = PigeonArchive.Import(file);

        using var target = new TestDatabase();
        var fresh = await SqlitePetStore.OpenAsync(target.Path, TestContext.Current.CancellationToken);
        await fresh.SavePetAsync(imported.Identity, TestContext.Current.CancellationToken);

        var restored = Assert.Single(await fresh.LoadPetsAsync(TestContext.Current.CancellationToken));
        Assert.Equal(card, restored);
        Assert.Equal("Сизарь", restored.Name);
        Assert.Equal(snapshot.Seed, restored.Seed);
    }

    [Fact]
    public void Archive_HasManifestSnapshotAndJournal()
    {
        var snapshot = TestDatabase.RunSimulation(1, 100).CreateSnapshot();
        using var file = new MemoryStream();

        PigeonArchive.Export(file, new PigeonArchiveContent(Card(snapshot.Seed), snapshot, []));
        file.Position = 0;
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);

        Assert.Equal(["journal.json", "manifest.json", "snapshot.json"], zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));

        using var reader = new StreamReader(zip.GetEntry("manifest.json")!.Open(), System.Text.Encoding.UTF8);
        using var manifest = JsonDocument.Parse(reader.ReadToEnd());
        var card = manifest.RootElement;
        // Имена полей и их написание — часть формата: переименование читало бы старые архивы молча.
        Assert.Equal("pigeon", card.GetProperty("format").GetString());
        Assert.Equal(PigeonArchive.CurrentFormatVersion, card.GetProperty("formatVersion").GetInt32());
        Assert.Equal("Сизарь", card.GetProperty("name").GetString());
        Assert.Equal(new DateTimeOffset(2026, 11, 26, 9, 30, 15, 123, TimeSpan.Zero), card.GetProperty("bornAt").GetDateTimeOffset());
        Assert.Equal((int)PlumageVariant.Black, card.GetProperty("plumage").GetInt32());
        Assert.Equal(PetIdentity.CurrentSchemaVersion, card.GetProperty("identitySchemaVersion").GetInt32());
    }

    [Fact]
    public void ArchiveFromANewerVersion_IsRefused()
    {
        using var file = new MemoryStream();
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(zip.CreateEntry("manifest.json").Open());
            writer.Write("""{"format":"pigeon","formatVersion":99,"schemaVersion":1,"snapshotFormatVersion":1,"petId":"9d3f5b71-2a4c-4e6b-8d0f-1b3d5f7a9c22","tick":0,"journalLength":0}""");
        }

        file.Position = 0;

        Assert.Throws<NotSupportedException>(() => PigeonArchive.Import(file));
    }

    /// <summary>
    /// Формат 1 карточки не содержал, а домен не допускает питомца без имени: такой архив
    /// отклоняется с внятной причиной, а не превращается в карточку-заглушку.
    /// </summary>
    [Fact]
    public void ArchiveWithoutACard_IsRefusedWithItsVersionInMind()
    {
        var snapshot = TestDatabase.RunSimulation(2, 100).CreateSnapshot();
        using var file = new MemoryStream();
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(zip, "manifest.json",
                $$"""{"format":"pigeon","formatVersion":1,"schemaVersion":1,"snapshotFormatVersion":{{snapshot.FormatVersion}},"petId":"{{Pet.Value}}","tick":{{snapshot.Tick}},"journalLength":{{snapshot.JournalLength}}}""");
            Write(zip, "snapshot.json", SnapshotSerializer.Serialize(snapshot));
            Write(zip, "journal.json", SnapshotSerializer.SerializeJournal([]));
        }

        file.Position = 0;

        var error = Assert.Throws<NotSupportedException>(() => PigeonArchive.Import(file));
        Assert.Contains("формат", error.Message);
    }

    /// <summary>Seed живёт в снимке, поэтому карточка с чужим seed — это архив о двух разных голубях.</summary>
    [Fact]
    public void ExportRefusesACardThatDoesNotMatchTheSnapshot()
    {
        var snapshot = TestDatabase.RunSimulation(3, 100).CreateSnapshot();
        using var file = new MemoryStream();

        var error = Assert.Throws<ArgumentException>(
            () => PigeonArchive.Export(file, new PigeonArchiveContent(Card(snapshot.Seed + 1), snapshot, [])));
        Assert.Contains("seed", error.Message);
    }

    [Fact]
    public void Import_RejectsZipBombBeyondUncompressedLimit()
    {
        var snapshot = TestDatabase.RunSimulation(4, 100).CreateSnapshot();
        using var file = new MemoryStream();
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(zip, "manifest.json", ValidManifestJson(snapshot));
            Write(zip, "snapshot.json", SnapshotSerializer.Serialize(snapshot));
            Write(zip, "journal.json", new string(' ', PigeonArchive.MaxJournalBytes + 1));
        }

        file.Position = 0;

        var error = Assert.Throws<InvalidDataException>(() => PigeonArchive.Import(file));
        Assert.Contains("размер", error.Message);
    }

    [Fact]
    public void Import_RejectsHostileSimulationOptions()
    {
        var baseline = TestDatabase.RunSimulation(5, 100).CreateSnapshot();
        var hostileCases = new[]
        {
            baseline with { Options = new SimulationOptions(TimeSpan.FromTicks(1), 50, 30) },
            baseline with { Options = new SimulationOptions(TimeSpan.FromMilliseconds(100), int.MaxValue, 30) },
        };

        foreach (var hostile in hostileCases)
        {
            using var file = new MemoryStream();
            PigeonArchive.Export(file, new PigeonArchiveContent(Card(hostile.Seed), hostile, []));
            file.Position = 0;

            var error = Assert.Throws<InvalidDataException>(() => PigeonArchive.Import(file));
            Assert.Contains("Параметры симуляции", error.Message);
        }

        var customOptions = new SimulationOptions(TimeSpan.FromMilliseconds(50), 20, 40);
        var customSnapshot = baseline with { Options = customOptions };
        using var customFile = new MemoryStream();
        PigeonArchive.Export(customFile, new PigeonArchiveContent(Card(customSnapshot.Seed), customSnapshot, []));
        customFile.Position = 0;

        var imported = PigeonArchive.Import(customFile, customOptions);
        Assert.Equal(customOptions, imported.Snapshot.Options);
    }

    [Fact]
    public void Import_RejectsExcessivePendingOrAffordanceOrJournalCounts()
    {
        var baseline = TestDatabase.RunSimulation(6, 100).CreateSnapshot();

        var tooManyPending = baseline with
        {
            Pending = [.. Enumerable.Range(1, PigeonArchive.MaxPendingEntries + 1)
                .Select(i => new JournalEntry(baseline.Tick + i, new UserPoked()))],
        };
        using (var file = new MemoryStream())
        {
            PigeonArchive.Export(file, new PigeonArchiveContent(Card(baseline.Seed), tooManyPending, []));
            file.Position = 0;
            Assert.Throws<InvalidDataException>(() => PigeonArchive.Import(file));
        }

        var tooManyAffordances = baseline with
        {
            Affordances = [.. Enumerable.Range(0, PigeonArchive.MaxAffordances + 1)
                .Select(i => new Pigeon.World.Abstractions.Affordance(
                    new Pigeon.Core.AffordanceId(i + 1),
                    new Pigeon.Core.PlaceKey($"p-{i}"),
                    Pigeon.World.Abstractions.AffordanceKind.PerchSpot,
                    0.5,
                    0.1,
                    TimeSpan.FromSeconds(1)))],
        };
        using (var file = new MemoryStream())
        {
            PigeonArchive.Export(file, new PigeonArchiveContent(Card(baseline.Seed), tooManyAffordances, []));
            file.Position = 0;
            Assert.Throws<InvalidDataException>(() => PigeonArchive.Import(file));
        }

        var tooManyJournalEntries = Enumerable.Range(1, PigeonArchive.MaxJournalEntries + 1)
            .Select(i => new JournalEntry(baseline.Tick + i, new UserPoked()))
            .ToArray();
        using (var file = new MemoryStream())
        {
            PigeonArchive.Export(file, new PigeonArchiveContent(Card(baseline.Seed), baseline, tooManyJournalEntries));
            file.Position = 0;
            Assert.Throws<InvalidDataException>(() => PigeonArchive.Import(file));
        }
    }

    [Theory]
    [InlineData("footing-lost", "99")]
    [InlineData("footing-lost", "4294967296")]
    [InlineData("action-finished", "99;1;0;")]
    [InlineData("action-finished", "0;1;99;")]
    [InlineData("action-finished", "0;1;1;99")]
    [InlineData("action-finished", "4294967296;1;0;")]
    public void Import_RejectsUnknownEnumCodesInJournalAndSnapshot(string eventType, string payload)
    {
        var snapshot = TestDatabase.RunSimulation(7, 100).CreateSnapshot();
        var hostileJournal = $$"""[{"tick":{{snapshot.Tick + 1}},"type":"{{eventType}}","payload":"{{payload}}"}]""";

        using (var file = new MemoryStream())
        {
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
            {
                Write(zip, "manifest.json", ValidManifestJson(snapshot));
                Write(zip, "snapshot.json", SnapshotSerializer.Serialize(snapshot));
                Write(zip, "journal.json", hostileJournal);
            }

            file.Position = 0;
            Assert.Throws<InvalidDataException>(() => PigeonArchive.Import(file));
        }

        var snapshotJson = SnapshotSerializer.Serialize(snapshot);
        var hostileSnapshot = snapshotJson.Replace(
            "\"pending\":[]",
            $"\"pending\":{hostileJournal}",
            StringComparison.Ordinal);
        Assert.NotEqual(snapshotJson, hostileSnapshot);

        using (var file = new MemoryStream())
        {
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
            {
                Write(zip, "manifest.json", ValidManifestJson(snapshot));
                Write(zip, "snapshot.json", hostileSnapshot);
                Write(zip, "journal.json", "[]");
            }

            file.Position = 0;
            Assert.Throws<InvalidDataException>(() => PigeonArchive.Import(file));
        }
    }

    private static string ValidManifestJson(SimulationSnapshot snapshot)
    {
        var card = Card(snapshot.Seed);
        var manifest = new ArchiveManifestDto(
            PigeonArchive.FormatName,
            PigeonArchive.CurrentFormatVersion,
            SqliteSchemaMigrator.LatestVersion,
            snapshot.FormatVersion,
            card.Id.Value,
            snapshot.Tick,
            snapshot.JournalLength,
            card.Name,
            card.BornAt,
            (int)card.Plumage,
            card.SchemaVersion);
        return JsonSerializer.Serialize(manifest, PersistenceJsonContext.Default.ArchiveManifestDto);
    }

    private static void Write(ZipArchive zip, string name, string json)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new System.Text.UTF8Encoding(false));
        writer.Write(json);
    }
}
