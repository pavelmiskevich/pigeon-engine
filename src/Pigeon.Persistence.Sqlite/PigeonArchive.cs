using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Pigeon.Core;
using Pigeon.Persistence.Sqlite.Serialization;
using Pigeon.Simulation;

namespace Pigeon.Persistence.Sqlite;

/// <summary>Содержимое файла <c>.pigeon</c>.</summary>
/// <param name="Identity">Неизменная карточка питомца: переезжает вместе со снимком (формат 2).</param>
/// <param name="JournalTail">Записи журнала после снимка.</param>
public sealed record PigeonArchiveContent(PetIdentity Identity, SimulationSnapshot Snapshot, IReadOnlyList<JournalEntry> JournalTail);

/// <summary>
/// Экспорт и импорт питомца одним файлом <c>.pigeon</c> (ТЗ §31): zip с <c>manifest.json</c>,
/// <c>snapshot.json</c> и <c>journal.json</c>. Формат 2 переносит и неизменную карточку питомца
/// (#101); seed карточка делит со снимком. Life Story и Memory войдут в формат, когда появятся
/// в домене (MVP-1).
/// </summary>
public static class PigeonArchive
{
    public const string FileExtension = ".pigeon";
    public const string FormatName = "pigeon";
    public const int CurrentFormatVersion = 2;

    /// <summary>Формат, с которого архив несёт карточку питомца; более старые карточку не содержат.</summary>
    public const int FirstVersionWithCard = 2;

    private const string ManifestEntry = "manifest.json";
    private const string SnapshotEntry = "snapshot.json";
    private const string JournalEntry = "journal.json";

    public static void Export(Stream destination, PigeonArchiveContent content)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(content);
        content.Identity.Validate();
        content.Snapshot.Validate();

        // Seed живёт в снимке, поэтому карточка с другим seed — это архив о двух разных голубях:
        // импорт восстановил бы карточку по снимку, то есть молча изменил бы её.
        if (content.Identity.Seed != content.Snapshot.Seed)
        {
            throw new ArgumentException(
                $"Карточка «{content.Identity.Name}» о seed {content.Identity.Seed}, а снимок — о seed {content.Snapshot.Seed}.");
        }

        var identity = content.Identity;
        var manifest = new ArchiveManifestDto(
            FormatName,
            CurrentFormatVersion,
            SqliteSchemaMigrator.LatestVersion,
            content.Snapshot.FormatVersion,
            identity.Id.Value,
            content.Snapshot.Tick,
            content.Snapshot.JournalLength,
            identity.Name,
            identity.BornAt,
            (int)identity.Plumage,
            identity.SchemaVersion);

        using var zip = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true);
        Write(zip, ManifestEntry, JsonSerializer.Serialize(manifest, PersistenceJsonContext.Default.ArchiveManifestDto));
        Write(zip, SnapshotEntry, SnapshotSerializer.Serialize(content.Snapshot));
        Write(zip, JournalEntry, SnapshotSerializer.SerializeJournal(content.JournalTail));
    }

    public static PigeonArchiveContent Import(Stream source)
    {
        ArgumentNullException.ThrowIfNull(source);

        using var zip = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
        var manifest = JsonSerializer.Deserialize(Read(zip, ManifestEntry), PersistenceJsonContext.Default.ArchiveManifestDto)
            ?? throw new InvalidDataException("Пустой manifest.json.");

        if (manifest.Format != FormatName)
        {
            throw new InvalidDataException($"Это не файл питомца: формат «{manifest.Format}».");
        }

        if (manifest.FormatVersion > CurrentFormatVersion)
        {
            throw new NotSupportedException(
                $"Файл питомца создан более новой версией приложения (формат {manifest.FormatVersion}).");
        }

        if (manifest.FormatVersion < FirstVersionWithCard)
        {
            // Карточки в формате 1 не было, а домен не допускает питомца без имени и рождения:
            // сочинять заглушку нечем, поэтому такой архив отклоняется явно.
            throw new NotSupportedException(
                $"Файл питомца создан в формате {manifest.FormatVersion}: в нём нет имени, момента рождения и окраса,"
                + $" перенос карточки появился в формате {FirstVersionWithCard}.");
        }

        var snapshot = SnapshotSerializer.Deserialize(Read(zip, SnapshotEntry));
        snapshot.Validate();
        var journal = SnapshotSerializer.DeserializeJournal(Read(zip, JournalEntry));

        if (snapshot.Tick != manifest.Tick || snapshot.JournalLength != manifest.JournalLength)
        {
            throw new InvalidDataException("manifest.json не соответствует snapshot.json.");
        }

        var identity = ReadCard(manifest, snapshot);
        identity.Validate();

        return new PigeonArchiveContent(identity, snapshot, journal);
    }

    /// <summary>Карточка из манифеста; seed берётся из снимка — он в архиве единственный.</summary>
    private static PetIdentity ReadCard(ArchiveManifestDto manifest, SimulationSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(manifest.Name) || manifest.BornAt is null || manifest.Plumage is null || manifest.IdentitySchemaVersion is null)
        {
            throw new InvalidDataException("В manifest.json не хватает полей карточки: имени, момента рождения, окраса и её версии.");
        }

        if (!Enum.IsDefined((PlumageVariant)manifest.Plumage.Value))
        {
            throw new InvalidDataException($"Неизвестный окрас в файле питомца: {manifest.Plumage.Value}.");
        }

        return new PetIdentity(
            new PetId(manifest.PetId),
            manifest.Name.Trim(),
            manifest.BornAt.Value.ToUniversalTime(),
            snapshot.Seed,
            (PlumageVariant)manifest.Plumage.Value,
            manifest.IdentitySchemaVersion.Value);
    }

    private static void Write(ZipArchive zip, string name, string json)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(json);
    }

    private static string Read(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name) ?? throw new InvalidDataException($"В файле питомца нет {name}.");
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
