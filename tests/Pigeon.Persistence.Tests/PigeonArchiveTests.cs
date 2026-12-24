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

    private static void Write(ZipArchive zip, string name, string json)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new System.Text.UTF8Encoding(false));
        writer.Write(json);
    }
}
