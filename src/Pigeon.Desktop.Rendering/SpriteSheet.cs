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

        var root = Read(jsonPath) ?? throw new InvalidDataException($"Пустой лист: {jsonPath}.");
        var meta = RequiredObject(Field(root, "meta"), "meta", jsonPath);
        var scale = ScaleOf(meta, jsonPath);

        var boxes = Field(root, "frames") as JsonArray
            ?? throw new InvalidDataException($"В листе {jsonPath} нет кадров.");
        var frames = boxes.Select((f, i) => FrameOf(f, i, boxes.Count, jsonPath)).ToList();

        var tag = SingleClipTag(meta, jsonPath);

        var imageName = RequiredText(Field(meta, "image"), "meta.image", jsonPath);
        var image = Path.Combine(Path.GetDirectoryName(jsonPath) ?? ".", imageName);
        using var encoded = SKImage.FromEncodedData(image) ?? throw new InvalidDataException($"Не читается изображение {image}.");
        CheckImage(Field(meta, "size"), encoded, frames, jsonPath, image);

        return new SpriteSheet(
            RequiredText(Field(tag, "name"), "meta.frameTags[0].name", jsonPath),
            scale,
            IsLooping(Field(tag, "repeat"), jsonPath),
            frames,
            ParseMetrics(meta, scale, jsonPath),
            encoded.ToRasterImage(ensurePixelData: true));
    }

    /// <summary>
    /// Имя картинки, которое называет лист на диске: задаёт его сам лист (Aseprite подписывает своё
    /// имя файла). Битый JSON, пустое или нестроковое <c>meta.image</c> — ошибка открытия каталога
    /// с именем листа, а не чужое исключение из каста и не позже — ошибка рисования (#74).
    /// </summary>
    internal static string ImageOf(string jsonPath) =>
        RequiredText(Field(Field(Read(jsonPath), "meta"), "image"), "meta.image", jsonPath);

    public void Dispose() => Image.Dispose();

    /// <summary>
    /// Разбирает JSON листа. Корень — объект: у массива или скаляра поля нет, а индексатор
    /// <see cref="JsonNode"/> бросил бы своё исключение, и поиск начался бы со стека загрузчика
    /// вместо имени файла (#74).
    /// </summary>
    private static JsonObject? Read(string jsonPath)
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

        return root switch
        {
            null => null,
            JsonObject sheet => sheet,
            var other => throw new InvalidDataException($"В листе {jsonPath} корень — не объект: {other.ToJsonString()}."),
        };
    }

    /// <summary>
    /// Тег единственного клипа. <c>SingleOrDefault()</c> бросал своё исключение сам, не доходя до
    /// внятного сообщения, а рядом с листами клипов лежит старый <c>atlas@Nx</c> с девятью тегами (#74).
    /// </summary>
    private static JsonNode SingleClipTag(JsonObject meta, string jsonPath)
    {
        var tags = Field(meta, "frameTags") as JsonArray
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
    /// Повтор по тегу: наш генератор пишет «0»/«1», экспорт Aseprite — «loop»/«once» (ADR-0023
    /// обещает любой источник этого формата), а лист от другого генератора может считать повторы
    /// числом: 0 — без конца, 1 — ровно один прогон. Пустая строка, узел не-строка и число повторов,
    /// которое движок листа не умеет, — ошибка, а не молчаливая анимация без повтора, в которой
    /// голубь прокручивает кадр один раз и замирает (#74).
    /// </summary>
    private static bool IsLooping(JsonNode? repeat, string jsonPath)
    {
        // Ключа нет или он null: лист старого генератора, где каждый клип шёл по кругу.
        if (repeat is null)
        {
            return true;
        }

        if (repeat is JsonValue count && count.TryGetValue(out int times))
        {
            return times switch
            {
                0 => true,
                1 => false,
                _ => throw UnknownRepeat(repeat, jsonPath),
            };
        }

        if (repeat is JsonValue word && word.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text))
        {
            return text.Trim().ToLowerInvariant() switch
            {
                "0" or "loop" => true,
                "1" or "once" => false,
                _ => throw UnknownRepeat(repeat, jsonPath),
            };
        }

        throw UnknownRepeat(repeat, jsonPath);
    }

    private static InvalidDataException UnknownRepeat(JsonNode repeat, string jsonPath) => new(
        $"В листе {jsonPath} непонятное repeat: {repeat.ToJsonString()}. Нужно «loop» или «0» — с повтором, «once» или «1» — один раз.");

    /// <summary>
    /// Картинка — ровно того размера, что заявлен в листе, и вмещает все кадры. Обрезанный при
    /// копировании PNG SkiaSharp не замечает: источник молча режется, и часть кадра просто пустая (#74).
    /// </summary>
    private static void CheckImage(JsonNode? size, SKImage image, List<SpriteFrame> frames, string jsonPath, string imagePath)
    {
        // meta.size — как у боевого генератора; старый лист без него всё равно проверяется ниже
        // по границам кадров.
        if (size is not null)
        {
            var box = RequiredObject(size, "meta.size", jsonPath);
            var width = RequiredInteger(box["w"], "meta.size.w", jsonPath);
            var height = RequiredInteger(box["h"], "meta.size.h", jsonPath);
            if (width != image.Width || height != image.Height)
            {
                throw new InvalidDataException(
                    $"Изображение {imagePath} — {image.Width}×{image.Height}, а meta.size листа {jsonPath} обещает " +
                    $"{width}×{height}. Файл обрезан или подменён — пересоберите листы.");
            }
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

    private static PigeonMetrics ParseMetrics(JsonObject meta, int scale, string jsonPath)
    {
        var pigeon = RequiredObject(Field(meta, "pigeon"), "meta.pigeon", jsonPath);
        var frame = RequiredObject(Field(pigeon, "logicalFrame"), "meta.pigeon.logicalFrame", jsonPath);
        var anchor = RequiredObject(Field(pigeon, "anchor"), "meta.pigeon.anchor", jsonPath);
        var shadow = Field(pigeon, "shadow")
            ?? throw new InvalidDataException($"В листе {jsonPath} нет meta.pigeon.shadow: лист собран старым генератором.");
        return new PigeonMetrics(
            new SKSize(
                RequiredNumber(Field(frame, "w"), "meta.pigeon.logicalFrame.w", jsonPath),
                RequiredNumber(Field(frame, "h"), "meta.pigeon.logicalFrame.h", jsonPath)),
            new SKPoint(
                RequiredNumber(Field(anchor, "x"), "meta.pigeon.anchor.x", jsonPath) / scale,
                RequiredNumber(Field(anchor, "y"), "meta.pigeon.anchor.y", jsonPath) / scale),
            RequiredNumber(Field(pigeon, "stride"), "meta.pigeon.stride", jsonPath),
            new ShadowSpec(
                RequiredNumber(Field(shadow, "x"), "meta.pigeon.shadow.x", jsonPath),
                RequiredNumber(Field(shadow, "y"), "meta.pigeon.shadow.y", jsonPath),
                RequiredNumber(Field(shadow, "radius"), "meta.pigeon.shadow.radius", jsonPath),
                RequiredNumber(Field(shadow, "flatten"), "meta.pigeon.shadow.flatten", jsonPath),
                RequiredNumber(Field(shadow, "alpha"), "meta.pigeon.shadow.alpha", jsonPath)));
    }

    /// <summary>
    /// Кадр листа: где лежит в листе, где стоит в исходном кадре и сколько длится. Поле называется
    /// вместе с номером кадра и листа — поиск идёт по имени файла, а не по стеку загрузчика (#74).
    /// </summary>
    private static SpriteFrame FrameOf(JsonNode? frame, int index, int total, string jsonPath)
    {
        var rect = Field(frame, "frame");
        var offset = Field(frame, "spriteSourceSize");
        var what = $"у кадра {index + 1} из {total}";
        return new SpriteFrame(
            SKRectI.Create(
                RequiredInteger(Field(rect, "x"), $"frame.x {what}", jsonPath),
                RequiredInteger(Field(rect, "y"), $"frame.y {what}", jsonPath),
                RequiredInteger(Field(rect, "w"), $"frame.w {what}", jsonPath),
                RequiredInteger(Field(rect, "h"), $"frame.h {what}", jsonPath)),
            new SKPointI(
                RequiredInteger(Field(offset, "x"), $"spriteSourceSize.x {what}", jsonPath),
                RequiredInteger(Field(offset, "y"), $"spriteSourceSize.y {what}", jsonPath)),
            RequiredInteger(Field(frame, "duration"), $"duration {what}", jsonPath));
    }

    /// <summary>
    /// Масштаб листа: генератор и Aseprite пишут его строкой («2»), лист мог его и не подписать —
    /// тогда это @1x. Каст строки и <c>int.Parse</c> давали <c>InvalidOperationException</c> и
    /// <c>FormatException</c> вместо внятной ошибки (#74).
    /// </summary>
    private static int ScaleOf(JsonObject meta, string jsonPath)
    {
        var scale = Field(meta, "scale");
        if (scale is null)
        {
            return 1;
        }

        if (scale is JsonValue value)
        {
            if (value.TryGetValue(out int whole))
            {
                return whole;
            }

            if (value.TryGetValue(out string? text) && int.TryParse(text, CultureInfo.InvariantCulture, out whole))
            {
                return whole;
            }
        }

        throw new InvalidDataException($"В листе {jsonPath} meta.scale — не число масштаба: {scale.ToJsonString()}.");
    }

    /// <summary>
    /// Поле узла листа. У скаляра или массива поля нет, а индексатор <see cref="JsonNode"/> бросил
    /// бы своё <see cref="InvalidOperationException"/> — поиск начинался бы со стека загрузчика
    /// вместо имени файла (#74).
    /// </summary>
    private static JsonNode? Field(JsonNode? node, string name) => (node as JsonObject)?[name];

    private static JsonObject RequiredObject(JsonNode? node, string what, string jsonPath)
    {
        if (node is null)
        {
            throw new InvalidDataException($"В листе {jsonPath} нет {what}.");
        }

        return node as JsonObject ?? throw new InvalidDataException($"В листе {jsonPath} {what} — не объект: {node.ToJsonString()}.");
    }

    private static int RequiredInteger(JsonNode? node, string what, string jsonPath)
    {
        if (node is null)
        {
            throw new InvalidDataException($"В листе {jsonPath} нет {what}.");
        }

        if (node is not JsonValue value || !value.TryGetValue(out int number))
        {
            throw new InvalidDataException($"В листе {jsonPath} {what} — не целое число: {node.ToJsonString()}.");
        }

        return number;
    }

    private static float RequiredNumber(JsonNode? node, string what, string jsonPath)
    {
        if (node is null)
        {
            throw new InvalidDataException($"В листе {jsonPath} нет {what}.");
        }

        if (node is not JsonValue value || !value.TryGetValue(out float number))
        {
            throw new InvalidDataException($"В листе {jsonPath} {what} — не число: {node.ToJsonString()}.");
        }

        return number;
    }

    private static string RequiredText(JsonNode? node, string what, string jsonPath)
    {
        if (node is null)
        {
            throw new InvalidDataException($"В листе {jsonPath} нет {what}.");
        }

        if (node is not JsonValue value || !value.TryGetValue(out string? text) || string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidDataException($"В листе {jsonPath} {what} — не строка или пуста: {node.ToJsonString()}.");
        }

        return text;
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

                // Имя картинки спрашиваем у самого листа: пустое или нестроковое meta.image — это
                // тоже недостающая картинка, а не каталог «прошедший проверку».
                var image = SpriteSheet.ImageOf(json);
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
