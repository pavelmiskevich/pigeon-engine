using System.Globalization;
using SkiaSharp;

namespace Pigeon.Desktop.Rendering.Tests;

/// <summary>
/// Маленькие листы в формате генератора, создаваемые в тесте: кадр 16×12 логических пикселей,
/// точка опоры (8, 10), обрезанные кадры 4×3 на сдвигах (5, 6) и (6, 6).
/// </summary>
internal sealed class TestSheets : IDisposable
{
    public static readonly SKColor First = SKColors.Red;
    public static readonly SKColor Second = SKColors.Lime;

    /// <summary>
    /// Полный набор поставки: клипы пишутся своим списком, а не по <see cref="SpriteLibrary.RequiredClips"/> —
    /// тогда тест падает и если в наборе продукта появился клип без листа.
    /// </summary>
    private static readonly string[] AllClips = ["idle", "peck", "walk", "hop", "takeoff", "fly", "land", "sleep", "sit"];

    private static readonly int[] AllBuckets = [1, 2, 3];

    /// <param name="full">
    /// Полный набор поставки: каждый клип в каждом бакете — то, что требует конструктор
    /// <see cref="SpriteLibrary"/>. Без него лежат только <c>idle</c> и <c>peck</c>.
    /// </param>
    public TestSheets(bool full = false)
    {
        Directory = Path.Combine(Path.GetTempPath(), "pigeon-sheets", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(Directory);
        foreach (var scale in AllBuckets)
        {
            foreach (var clip in full ? AllClips : new[] { "idle", "peck" })
            {
                Write(clip, scale, loop: clip != "peck", durationMs: clip == "peck" ? 50 : 100);
            }
        }
    }

    public string Directory { get; }

    public void Dispose()
    {
        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (IOException)
        {
            // Временный каталог: если файл ещё занят, его уберёт система.
        }
    }

    /// <summary>
    /// Лист с настроенным тегом или картинкой: <paramref name="repeat"/> пишет тег repeat как есть
    /// (null — как генератор: «0»/«1» по <paramref name="loop"/>), <paramref name="repeatKey"/> —
    /// писать ли ключ вовсе, <paramref name="tags"/> — сколько тегов кадров положить,
    /// <paramref name="imageShrink"/> — насколько PNG окажется меньше заявленного meta.size,
    /// <paramref name="declareSize"/> — писать ли meta.size вовсе. Возвращает путь к JSON.
    /// </summary>
    public string Write(
        string clip,
        int scale,
        bool loop = true,
        int durationMs = 100,
        string? repeat = null,
        bool repeatKey = true,
        int? tags = 1,
        int imageShrink = 0,
        bool declareSize = true)
    {
        var w = 4 * scale;
        var h = 3 * scale;
        var sheetWidth = (2 * w) + 1;
        var sheetHeight = h;
        using (var surface = SKSurface.Create(new SKImageInfo(sheetWidth - imageShrink, sheetHeight, SKColorType.Rgba8888, SKAlphaType.Premul)))
        {
            surface.Canvas.Clear(SKColors.Transparent);
            using var paint = new SKPaint();
            paint.Color = First;
            surface.Canvas.DrawRect(0, 0, w, h, paint);
            paint.Color = Second;
            surface.Canvas.DrawRect(w + 1, 0, w, h, paint);
            using var image = surface.Snapshot();
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(Path.Combine(Directory, $"{clip}@{scale}x.png"), data.ToArray());
        }

        string Frame(int x, int ox) => string.Create(CultureInfo.InvariantCulture,
            $$"""{ "frame": { "x": {{x}}, "y": 0, "w": {{w}}, "h": {{h}} }, "trimmed": true, "spriteSourceSize": { "x": {{ox * scale}}, "y": {{6 * scale}}, "w": {{w}}, "h": {{h}} }, "sourceSize": { "w": {{16 * scale}}, "h": {{12 * scale}} }, "duration": {{durationMs}} }""");

        var value = repeat ?? (loop ? "0" : "1");
        var tag = repeatKey
            ? $$"""{ "name": "{{clip}}", "from": 0, "to": 1, "direction": "forward", "repeat": "{{value}}" }"""
            : $$"""{ "name": "{{clip}}", "from": 0, "to": 1, "direction": "forward" }""";

        var frameTags = (tags ?? 1) switch
        {
            0 => "[]",
            1 => $"[ {tag} ]",
            var n => $"[ {string.Join(", ", Enumerable.Repeat(tag, n))} ]",
        };

        // meta.size — как у боевого генератора: он нужен проверке, что PNG не обрезан.
        var size = declareSize
            ? string.Create(CultureInfo.InvariantCulture, $", \"size\": {{ \"w\": {sheetWidth}, \"h\": {sheetHeight} }}")
            : string.Empty;

        var json = string.Create(CultureInfo.InvariantCulture, $$"""
            {
              "frames": [ {{Frame(0, 5)}}, {{Frame(w + 1, 6)}} ],
              "meta": {
                "image": "{{clip}}@{{scale}}x.png",
                "scale": "{{scale}}"{{size}},
                "frameTags": {{frameTags}},
                "pigeon": {
                  "logicalFrame": { "w": 16, "h": 12 },
                  "anchor": { "x": {{8 * scale}}, "y": {{10 * scale}} },
                  "stride": 4,
                  "shadow": { "x": 8, "y": 10, "radius": 6, "flatten": 0.5, "alpha": 0.5 }
                }
              }
            }
            """);
        File.WriteAllText(Path.Combine(Directory, $"{clip}@{scale}x.json"), json);
        return Path.Combine(Directory, $"{clip}@{scale}x.json");
    }
}
