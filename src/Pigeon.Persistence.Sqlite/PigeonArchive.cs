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

    /// <summary>Предел распакованного размера <c>manifest.json</c> (защита от zip-бомбы, #54).</summary>
    public const int MaxManifestBytes = 64 * 1024;

    /// <summary>Предел распакованного размера <c>snapshot.json</c> (защита от zip-бомбы, #54).</summary>
    public const int MaxSnapshotBytes = 2 * 1024 * 1024;

    /// <summary>Предел распакованного размера <c>journal.json</c> (защита от zip-бомбы, #54).</summary>
    public const int MaxJournalBytes = 16 * 1024 * 1024;

    /// <summary>Общий предел распакованных данных при импорте архива (#54).</summary>
    public const int MaxTotalUncompressedBytes = MaxManifestBytes + MaxSnapshotBytes + MaxJournalBytes;

    public const int MaxJournalEntries = 100_000;
    public const int MaxPendingEntries = 1_024;
    public const int MaxRandomStreams = 64;
    public const int MaxAffordances = 512;
    public const int MaxCooldowns = 64;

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

    public static PigeonArchiveContent Import(Stream source, SimulationOptions? expectedOptions = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        expectedOptions ??= SimulationOptions.Desktop;
        expectedOptions.Validate();

        using var zip = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
        long remainingBytes = MaxTotalUncompressedBytes;

        var manifestJson = Read(zip, ManifestEntry, MaxManifestBytes, ref remainingBytes);
        ArchiveManifestDto manifest;
        try
        {
            manifest = JsonSerializer.Deserialize(manifestJson, PersistenceJsonContext.Default.ArchiveManifestDto)
                ?? throw new InvalidDataException("Пустой manifest.json.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Повреждённый manifest.json.", error);
        }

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

        SimulationSnapshot snapshot;
        IReadOnlyList<JournalEntry> journal;
        try
        {
            snapshot = SnapshotSerializer.Deserialize(Read(zip, SnapshotEntry, MaxSnapshotBytes, ref remainingBytes));
            journal = SnapshotSerializer.DeserializeJournal(Read(zip, JournalEntry, MaxJournalBytes, ref remainingBytes));
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Повреждённый snapshot.json или journal.json.", error);
        }

        ValidateCollectionLimits(snapshot, journal);

        if (snapshot.Options != expectedOptions)
        {
            throw new InvalidDataException("Параметры симуляции в файле питомца не соответствуют ожидаемым параметрам хоста.");
        }

        try
        {
            snapshot.Validate();
            ValidateEntries(snapshot.Pending, snapshot.Tick, "snapshot.pending");
            ValidateEntries(journal, snapshot.Tick, JournalEntry);
            _ = PigeonSimulation.Restore(snapshot);
        }
        catch (ArgumentException error)
        {
            throw new InvalidDataException("Содержимое файла питомца не прошло проверку.", error);
        }

        if (snapshot.Tick != manifest.Tick || snapshot.JournalLength != manifest.JournalLength)
        {
            throw new InvalidDataException("manifest.json не соответствует snapshot.json.");
        }

        var identity = ReadCard(manifest, snapshot);
        identity.Validate();

        return new PigeonArchiveContent(identity, snapshot, journal);
    }

    private static void ValidateCollectionLimits(SimulationSnapshot snapshot, IReadOnlyList<JournalEntry> journal)
    {
        if (snapshot.Pending is null || snapshot.RandomStreams is null || snapshot.Affordances is null || snapshot.Cooldowns is null)
        {
            throw new InvalidDataException("В снимке отсутствуют обязательные коллекции.");
        }

        if (snapshot.Pending.Count > MaxPendingEntries)
        {
            throw new InvalidDataException($"Слишком много неприменённых входов в снимке: {snapshot.Pending.Count} (предел {MaxPendingEntries}).");
        }

        if (snapshot.RandomStreams.Count > MaxRandomStreams)
        {
            throw new InvalidDataException($"Слишком много потоков случайности в снимке: {snapshot.RandomStreams.Count} (предел {MaxRandomStreams}).");
        }

        if (snapshot.Affordances.Count > MaxAffordances)
        {
            throw new InvalidDataException($"Слишком много affordances в снимке: {snapshot.Affordances.Count} (предел {MaxAffordances}).");
        }

        if (snapshot.Cooldowns.Count > MaxCooldowns)
        {
            throw new InvalidDataException($"Слишком много кулдаунов в снимке: {snapshot.Cooldowns.Count} (предел {MaxCooldowns}).");
        }

        if (journal.Count > MaxJournalEntries)
        {
            throw new InvalidDataException($"Слишком много записей в журнале: {journal.Count} (предел {MaxJournalEntries}).");
        }
    }

    private static void ValidateEntries(IReadOnlyList<JournalEntry> entries, long snapshotTick, string sourceName)
    {
        var previousTick = snapshotTick;
        foreach (var entry in entries)
        {
            if (entry.Event is null)
            {
                throw new InvalidDataException($"Пустой вход в {sourceName}.");
            }

            if (entry.Tick <= snapshotTick)
            {
                throw new InvalidDataException($"Запись в {sourceName} относится к уже выполненному тику ({entry.Tick} <= {snapshotTick}).");
            }

            if (entry.Tick < previousTick)
            {
                throw new InvalidDataException($"Нарушен порядок тиков в {sourceName}: {entry.Tick} после {previousTick}.");
            }

            previousTick = entry.Tick;
        }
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

    private static string Read(ZipArchive zip, string name, int maxBytes, ref long remainingBytes)
    {
        var entry = zip.GetEntry(name) ?? throw new InvalidDataException($"В файле питомца нет {name}.");
        var budget = Math.Min(maxBytes, remainingBytes);
        if (entry.Length > budget)
        {
            throw new InvalidDataException($"Запись {name} превышает допустимый размер ({budget} байт).");
        }

        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        long totalRead = 0;
        while (true)
        {
            var read = stream.Read(chunk, 0, chunk.Length);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
            if (totalRead > budget)
            {
                throw new InvalidDataException($"Запись {name} превышает допустимый размер ({budget} байт).");
            }

            buffer.Write(chunk, 0, read);
        }

        remainingBytes -= totalRead;
        buffer.Position = 0;
        using var reader = new StreamReader(buffer, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
