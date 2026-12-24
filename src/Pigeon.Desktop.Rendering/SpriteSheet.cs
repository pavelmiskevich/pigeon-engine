using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SkiaSharp;

namespace Pigeon.Desktop.Rendering;

/// <summary>
/// Кадр в листе: где лежит (<see cref="Source"/>) и где стоит внутри исходного, необрезанного
/// кадра (<see cref="Offset"/>). Пиксели — листа этого масштаба.
/// </summary>
public readonly record struct SpriteFrame(SKRectI Source, SKPointI Offset, int DurationMs);

/// <summary>Тень на земле в логических пикселях кадра: центр, радиус, сплющивание, непрозрачность.</summary>
public sealed record ShadowSpec(float X, float Y, float Radius, float Flatten, float Alpha);

/// <summary>
/// Геометрия голубя в логических пикселях (ADR-0023, <c>meta.pigeon</c>): размер кадра, точка
/// опоры — середина между стопами на земле — и длина шага за цикл walk.
/// </summary>
public sealed record PigeonMetrics(SKSize Frame, SKPoint Anchor, float Stride, ShadowSpec Shadow);

/// <summary>
/// Лист одного клипа в одном масштабе (формат Aseprite JSON, ADR-0023): кадры обрезаны по
/// содержимому и плотно уложены. Изображение декодируется сразу при загрузке.
/// </summary>
public sealed class SpriteSheet : IDisposable
{
    private SpriteSheet(string clip, int scale, bool loop, IReadOnlyList<SpriteFrame> frames, PigeonMetrics metrics, SKImage image)
    {
        Clip = clip;
        Scale = scale;
        Loop = loop;
        Frames = frames;
        Metrics = metrics;
        Image = image;
    }

    public string Clip { get; }

    /// <summary>Во сколько раз лист крупнее логических пикселей.</summary>
    public int Scale { get; }

    public bool Loop { get; }

    public IReadOnlyList<SpriteFrame> Frames { get; }

    public PigeonMetrics Metrics { get; }

    public SKImage Image { get; }

    /// <summary>Сколько памяти занимает декодированный лист.</summary>
    public long Bytes => (long)Image.Width * Image.Height * 4;

    /// <summary>Читает лист из JSON и PNG рядом с ним.</summary>
    public static SpriteSheet Load(string jsonPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(jsonPath);

        var root = JsonNode.Parse(File.ReadAllText(jsonPath)) ?? throw new InvalidDataException($"Пустой лист: {jsonPath}.");
        var meta = root["meta"] ?? throw new InvalidDataException($"В листе {jsonPath} нет meta.");
        var scale = int.Parse((string?)meta["scale"] ?? "1", CultureInfo.InvariantCulture);

        var frames = (root["frames"]?.AsArray() ?? throw new InvalidDataException($"В листе {jsonPath} нет кадров."))
            .Select(f => new SpriteFrame(
                SKRectI.Create((int)f!["frame"]!["x"]!, (int)f["frame"]!["y"]!, (int)f["frame"]!["w"]!, (int)f["frame"]!["h"]!),
                new SKPointI((int)f["spriteSourceSize"]!["x"]!, (int)f["spriteSourceSize"]!["y"]!),
                (int)f["duration"]!))
            .ToList();

        var tag = SingleClipTag(meta, jsonPath);

        var image = Path.Combine(Path.GetDirectoryName(jsonPath) ?? ".", (string)meta["image"]!);
        using var encoded = SKImage.FromEncodedData(image) ?? throw new InvalidDataException($"Не читается изображение {image}.");
        CheckImage(meta, encoded, frames, jsonPath, image);

        return new SpriteSheet(
            (string)tag["name"]!,
            scale,
            IsLooping((string?)tag["repeat"], jsonPath),
            frames,
            ParseMetrics(meta["pigeon"] ?? throw new InvalidDataException($"В листе {jsonPath} нет meta.pigeon."), scale),
            encoded.ToRasterImage(ensurePixelData: true));
    }

    public void Dispose() => Image.Dispose();

    /// <summary>
    /// Тег единственного клипа. <c>SingleOrDefault()</c> бросал своё исключение сам, не доходя до
    /// внятного сообщения, а рядом с листами клипов лежит старый <c>atlas@Nx</c> с девятью тегами (#74).
    /// </summary>
    private static JsonNode SingleClipTag(JsonNode meta, string jsonPath)
    {
        var tags = meta["frameTags"] as JsonArray
            ?? throw new InvalidDataException($"В листе {jsonPath} нет meta.frameTags: лист должен описывать один клип одним тегом.");
        if (tags.Count != 1)
        {
            throw new InvalidDataException(
                $"В листе {jsonPath} тегов кадров: {tags.Count}, а нужен один. Лист клипа описывает ровно один клип; " +
                "atlas@Nx — атлас старого образца, для движка клипов он не годится.");
        }

        return tags[0]!;
    }

    /// <summary>
    /// Повтор по тегу: наш генератор пишет «0»/«1», Aseprite пишет «loop»/«once» (ADR-0023 обещает
    /// любой источник этого формата). Неизвестное значение — ошибка, а не молчаливая анимация без
    /// повтора, в которой голубь прокручивает кадр один раз и замирает (#74).
    /// </summary>
    private static bool IsLooping(string? repeat, string jsonPath) => repeat?.Trim().ToLowerInvariant() switch
    {
        null or "" or "0" or "loop" => true,
        "1" or "once" => false,
        _ => throw new InvalidDataException(
            $"В листе {jsonPath} непонятное repeat: «{repeat}». Нужно «loop» или «0» — с повтором, «once» или «1» — один раз."),
    };

    /// <summary>
    /// Картинка — ровно того размера, что заявлен в листе, и вмещает все кадры. Обрезанный при
    /// копировании PNG SkiaSharp не замечает: источник молча режется, и часть кадра просто пустая (#74).
    /// </summary>
    private static void CheckImage(JsonNode meta, SKImage image, List<SpriteFrame> frames, string jsonPath, string imagePath)
    {
        var declared = meta["size"];
        if (declared is not null && ((int)declared["w"]! != image.Width || (int)declared["h"]! != image.Height))
        {
            throw new InvalidDataException(
                $"Изображение {imagePath} — {image.Width}×{image.Height}, а meta.size листа {jsonPath} обещает " +
                $"{(int)declared["w"]!}×{(int)declared["h"]!}. Файл обрезан или подменён — пересоберите листы.");
        }

        for (var i = 0; i < frames.Count; i++)
        {
            var source = frames[i].Source;
            if (source.Left < 0 || source.Top < 0 || source.Right > image.Width || source.Bottom > image.Height)
            {
                throw new InvalidDataException(
                    $"Кадр {i + 1} из {frames.Count} листа {jsonPath} выходит за изображение {imagePath} " +
                    $"({image.Width}×{image.Height}).");
            }
        }
    }

    private static PigeonMetrics ParseMetrics(JsonNode pigeon, int scale)
    {
        var frame = pigeon["logicalFrame"]!;
        var shadow = pigeon["shadow"] ?? throw new InvalidDataException("В meta.pigeon нет тени: лист собран старым генератором.");
        return new PigeonMetrics(
            new SKSize((float)frame["w"]!, (float)frame["h"]!),
            new SKPoint((float)pigeon["anchor"]!["x"]! / scale, (float)pigeon["anchor"]!["y"]! / scale),
            (float)pigeon["stride"]!,
            new ShadowSpec((float)shadow["x"]!, (float)shadow["y"]!, (float)shadow["radius"]!, (float)shadow["flatten"]!, (float)shadow["alpha"]!));
    }
}

/// <summary>
/// Листы голубя в каталоге: <c>{клип}@{масштаб}x.json</c>. Клип грузится при первом обращении и
/// выгружается, если долго не нужен, — в памяти только то, что голубь сейчас делает.
/// </summary>
public sealed class SpriteLibrary : IDisposable
{
    /// <summary>
    /// Клипы, которые просит сцена: <see cref="PigeonStage.ClipFor"/> называет каждый из них при
    /// какой-нибудь походке или намерении. Список сверяет со сценой тест.
    /// </summary>
    public static readonly IReadOnlyList<string> RequiredClips = ["walk", "hop", "takeoff", "fly", "land", "sleep", "sit", "peck", "idle"];

    /// <summary>Бакеты масштаба из <see cref="BucketFor"/>.</summary>
    public static readonly IReadOnlyList<int> Buckets = [1, 2, 3];

    private readonly string _directory;
    private readonly Dictionary<(string Clip, int Scale), (SpriteSheet Sheet, TimeSpan LastUsed)> _loaded = [];

    public SpriteLibrary(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        RequireCompleteCatalog(directory);
        _directory = directory;
    }

    /// <summary>
    /// Проверяет весь боевой набор до первого кадра. Листы грузятся лениво, и недостающий файл
    /// прилетал <c>FileNotFoundException</c> в поток отрисовки в момент первой команды сна или взлёта —
    /// голубь просто исчезал (#74). Здесь проверяется наличие JSON и картинки, которую он называет;
    /// содержимое листа проверяет <see cref="SpriteSheet.Load"/>.
    /// </summary>
    private static void RequireCompleteCatalog(string directory)
    {
        var missing = new List<string>();
        foreach (var clip in RequiredClips)
        {
            foreach (var bucket in Buckets)
            {
                var json = Path.Combine(directory, $"{clip}@{bucket}x.json");
                if (!File.Exists(json))
                {
                    missing.Add($"{clip}@{bucket}x.json");
                    continue;
                }

                var image = ImageOf(json);
                if (!File.Exists(Path.Combine(directory, image)))
                {
                    missing.Add($"{image} для {clip}@{bucket}x.json");
                }
            }
        }

        if (missing.Count > 0)
        {
            throw new DirectoryNotFoundException(
                $"В «{directory}» нет листов голубя: {string.Join(", ", missing)}. " +
                "Соберите их: dotnet run --project tools/Pigeon.SpriteBake -c Release");
        }
    }

    /// <summary>
    /// Имя картинки листа: задаёт сам лист (Aseprite подписывает своё имя файла), поэтому читаем
    /// <c>meta.image</c>, а не угадываем по шаблону. Битый JSON — ошибка открытия каталога, а не
    /// позже — ошибка рисования.
    /// </summary>
    private static string ImageOf(string jsonPath)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(File.ReadAllText(jsonPath));
        }
        catch (JsonException broken)
        {
            throw new InvalidDataException($"Лист {jsonPath} не читается как JSON: {broken.Message}", broken);
        }

        return (string?)root?["meta"]?["image"]
            ?? throw new InvalidDataException($"В листе {jsonPath} нет meta.image.");
    }

    /// <summary>Сколько листов сейчас в памяти.</summary>
    public int LoadedCount => _loaded.Count;

    public long LoadedBytes => _loaded.Values.Sum(l => l.Sheet.Bytes);

    /// <summary>
    /// Лист наименьшего масштаба, не меньшего нужного (ADR-0023): кадр при выводе только
    /// уменьшается, а лишняя память не тратится.
    /// </summary>
    public static int BucketFor(double displayScale) => displayScale <= 1.0 ? 1 : displayScale <= 2.0 ? 2 : 3;

    public SpriteSheet Get(string clip, int scale, TimeSpan now)
    {
        ArgumentException.ThrowIfNullOrEmpty(clip);

        if (!_loaded.TryGetValue((clip, scale), out var entry))
        {
            entry = (SpriteSheet.Load(Path.Combine(_directory, $"{clip}@{scale}x.json")), now);
        }

        _loaded[(clip, scale)] = (entry.Sheet, now);
        return entry.Sheet;
    }

    /// <summary>Выгружает листы, которые не запрашивались дольше <paramref name="idle"/>.</summary>
    public int ReleaseUnused(TimeSpan now, TimeSpan idle)
    {
        var stale = _loaded.Where(l => now - l.Value.LastUsed > idle).Select(l => l.Key).ToList();
        foreach (var key in stale)
        {
            _loaded[key].Sheet.Dispose();
            _loaded.Remove(key);
        }

        return stale.Count;
    }

    public void Dispose()
    {
        foreach (var (sheet, _) in _loaded.Values)
        {
            sheet.Dispose();
        }

        _loaded.Clear();
    }
}
