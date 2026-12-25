using System.Text.Json.Nodes;
using Pigeon.Core;
using Pigeon.World.Desktop.Locomotion;
using SkiaSharp;

namespace Pigeon.Desktop.Rendering.Tests;

/// <summary>Листы, библиотека клипов и выбор кадра (ADR-0023, M1.4).</summary>
public sealed class SpriteTests : IDisposable
{
    private readonly TestSheets _sheets = new();

    public void Dispose() => _sheets.Dispose();

    [Fact]
    public void Sheet_ReadsTrimmedFramesAndMetricsInLogicalPixels()
    {
        using var sheet = SpriteSheet.Load(Path.Combine(_sheets.Directory, "idle@2x.json"));

        Assert.Equal("idle", sheet.Clip);
        Assert.Equal(2, sheet.Scale);
        Assert.True(sheet.Loop);
        Assert.Equal(new SpriteFrame(SKRectI.Create(9, 0, 8, 6), new SKPointI(12, 12), 100), sheet.Frames[1]);
        Assert.Equal(new SKPoint(8, 10), sheet.Metrics.Anchor);
        Assert.Equal(new SKSize(16, 12), sheet.Metrics.Frame);
        Assert.Equal(17 * 6 * 4, sheet.Bytes);
    }

    [Fact]
    public void Library_LoadsClipsOnDemandAndReleasesUnusedOnes()
    {
        // Каталог боевого набора: библиотека требует все листы сразу (#74).
        using var sheets = new TestSheets(full: true);
        using var library = new SpriteLibrary(sheets.Directory);

        Assert.Equal(0, library.LoadedCount);
        var idle = library.Get("idle", 1, TimeSpan.Zero);
        Assert.Same(idle, library.Get("idle", 1, TimeSpan.FromSeconds(5)));
        library.Get("peck", 2, TimeSpan.FromSeconds(1));
        Assert.Equal(2, library.LoadedCount);

        Assert.Equal(1, library.ReleaseUnused(TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(36)));
        Assert.Equal(1, library.LoadedCount);
        Assert.Equal("idle", library.Get("idle", 1, TimeSpan.FromSeconds(40)).Clip);
    }

    [Fact]
    public void Library_RefusesADirectoryWithoutSheets()
    {
        Assert.Throws<DirectoryNotFoundException>(() => new SpriteLibrary(Path.GetTempPath()));
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(1.0)]
    [InlineData(2.0)]
    [InlineData(10.0)]
    public void Bucket_ForAnyDisplayScale_HasASheetInTheCatalog(double displayScale)
    {
        Assert.Contains(SpriteLibrary.BucketFor(displayScale), SpriteLibrary.Buckets);
    }

    [Theory]
    [InlineData(0.62, 1)]
    [InlineData(1.0, 1)]
    [InlineData(1.085, 2)]
    [InlineData(2.0, 2)]
    [InlineData(2.2, 3)]
    public void Bucket_IsTheSmallestNotBelowTheDisplayScale(double scale, int bucket)
    {
        Assert.Equal(bucket, SpriteLibrary.BucketFor(scale));
    }

    [Fact]
    public void LoopingClip_CyclesByFrameDurations()
    {
        using var sheet = SpriteSheet.Load(Path.Combine(_sheets.Directory, "idle@1x.json"));
        var player = new ClipPlayer();
        player.Play("idle", TimeSpan.FromSeconds(10));

        Assert.Equal(0, player.FrameAt(sheet, TimeSpan.FromSeconds(10.05)));
        Assert.Equal(1, player.FrameAt(sheet, TimeSpan.FromSeconds(10.15)));
        Assert.Equal(0, player.FrameAt(sheet, TimeSpan.FromSeconds(10.25)));
        Assert.Equal(TimeSpan.FromSeconds(10.3), player.NextChange(sheet, TimeSpan.FromSeconds(10.25)));

        player.Play("idle", TimeSpan.FromSeconds(11));
        Assert.Equal(1, player.FrameAt(sheet, TimeSpan.FromSeconds(11.15)));
        Assert.Equal(0, player.FrameAt(sheet, TimeSpan.FromSeconds(11.05)));
    }

    [Fact]
    public void OneShotClip_StopsOnItsLastFrame()
    {
        using var sheet = SpriteSheet.Load(Path.Combine(_sheets.Directory, "peck@1x.json"));
        var player = new ClipPlayer();
        player.Play("peck", TimeSpan.Zero);

        Assert.Equal(1, player.FrameAt(sheet, TimeSpan.FromMilliseconds(60)));
        Assert.Equal(1, player.FrameAt(sheet, TimeSpan.FromSeconds(5)));
        Assert.Equal(TimeSpan.MaxValue, player.NextChange(sheet, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void WalkFrame_FollowsTheWalkedPathNotTheClock()
    {
        // Шаг рисунка — 4 логических пикселя на цикл из двух кадров.
        using var sheet = SpriteSheet.Load(Path.Combine(_sheets.Directory, "idle@1x.json"));

        Assert.Equal(0, ClipPlayer.FrameByDistance(sheet, 0));
        Assert.Equal(0, ClipPlayer.FrameByDistance(sheet, 1.9));
        Assert.Equal(1, ClipPlayer.FrameByDistance(sheet, 2.1));
        Assert.Equal(0, ClipPlayer.FrameByDistance(sheet, 4.1));
        Assert.Equal(1, ClipPlayer.FrameByDistance(sheet, 4002.5));
    }

    [Fact]
    public void ScaleTransition_SnapsFirstThenEasesToTheTarget()
    {
        var scale = new ScaleTransition(TimeSpan.FromMilliseconds(400));

        scale.SetTarget(1.75, TimeSpan.Zero);
        Assert.Equal(1.75, scale.Value(TimeSpan.Zero));
        Assert.False(scale.IsAnimating(TimeSpan.Zero));

        scale.SetTarget(1.0, TimeSpan.FromSeconds(1));
        Assert.Equal(1.375, scale.Value(TimeSpan.FromSeconds(1.2)), 1e-9);
        Assert.True(scale.IsAnimating(TimeSpan.FromSeconds(1.2)));
        Assert.Equal(1.0, scale.Value(TimeSpan.FromSeconds(1.4)));
        Assert.False(scale.IsAnimating(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void ScaleTransition_RetargetsSmoothlyFromWhereItIs()
    {
        var scale = new ScaleTransition(TimeSpan.FromMilliseconds(400));
        scale.SetTarget(2.0, TimeSpan.Zero);
        scale.SetTarget(1.0, TimeSpan.FromSeconds(1));
        var midway = scale.Value(TimeSpan.FromSeconds(1.2));

        scale.SetTarget(1.5, TimeSpan.FromSeconds(1.2));

        Assert.Equal(midway, scale.Value(TimeSpan.FromSeconds(1.2)), 1e-12);
        Assert.Equal(1.5, scale.Value(TimeSpan.FromSeconds(1.6)));
    }

    /// <summary>
    /// Набор клипов, который stage действительно просит: проверяем его у самого
    /// <see cref="PigeonStage.ClipFor"/>, чтобы тест не разъехался с анимациями продукта.
    /// </summary>
    [Fact]
    public void RequiredClips_AreTheClipsTheStageAsksFor()
    {
        var fromStage = (from gait in Enum.GetValues<Gait>()
                         from intent in Enum.GetValues<IntentKind>()
                         select PigeonStage.ClipFor(gait, intent)).Distinct().Order(StringComparer.Ordinal);

        Assert.Equal(fromStage, SpriteLibrary.RequiredClips.Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// Боевой набор: каждый клип в каждом бакете открывается — иначе отсутствующий лист виден
    /// только в момент первой команды сна, в потоке отрисовки (#74).
    /// </summary>
    [Fact]
    public void Library_OpenCatalogSuppliesEveryClipInEveryBucket()
    {
        using var sheets = new TestSheets(full: true);
        using var library = new SpriteLibrary(sheets.Directory);

        foreach (var clip in SpriteLibrary.RequiredClips)
        {
            foreach (var bucket in SpriteLibrary.Buckets)
            {
                var sheet = library.Get(clip, bucket, TimeSpan.Zero);
                Assert.Equal(clip, sheet.Clip);
                Assert.Equal(bucket, sheet.Scale);
                Assert.NotEmpty(sheet.Frames);
            }
        }

        Assert.Equal(SpriteLibrary.RequiredClips.Count * SpriteLibrary.Buckets.Count, library.LoadedCount);
    }

    /// <summary>
    /// Тот же набор, но собранный настоящим запекателем: синтетические листы не доказывают, что
    /// поставку, которую грузит приложение, движок открывает (#74). Здесь же старый atlas@1x —
    /// он лежит в том же каталоге и под шаблон клипа не годится.
    /// </summary>
    [Fact]
    public async Task Library_OpenedOnTheBakedCatalog_SuppliesEveryClipOfTheStage()
    {
        using var catalog = await BakedCatalog.BakeAsync();
        using var library = new SpriteLibrary(catalog.Directory);

        var clips = (from gait in Enum.GetValues<Gait>()
                     from intent in Enum.GetValues<IntentKind>()
                     select PigeonStage.ClipFor(gait, intent)).Distinct();

        foreach (var clip in clips)
        {
            foreach (var bucket in SpriteLibrary.Buckets)
            {
                var sheet = library.Get(clip, bucket, TimeSpan.Zero);

                Assert.Equal(clip, sheet.Clip);
                Assert.Equal(bucket, sheet.Scale);
                Assert.NotEmpty(sheet.Frames);
            }
        }

        // Повтор боевого листа — тот самый repeat из ADR-0023: у idle цикл, у peck один прогон.
        Assert.True(library.Get("idle", 1, TimeSpan.Zero).Loop);
        Assert.False(library.Get("peck", 1, TimeSpan.Zero).Loop);

        var atlas = Assert.Throws<InvalidDataException>(
            () => SpriteSheet.Load(Path.Combine(catalog.Directory, "atlas@1x.json")));

        Assert.Contains("atlas@1x.json", atlas.Message, StringComparison.Ordinal);
        Assert.Contains("тегов кадров: 9", atlas.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Library_RefusesACatalogWithAMissingSheet()
    {
        using var sheets = new TestSheets(full: true);
        File.Delete(Path.Combine(sheets.Directory, "sleep@3x.json"));

        var error = Assert.Throws<DirectoryNotFoundException>(() => new SpriteLibrary(sheets.Directory));

        Assert.Contains("sleep@3x.json", error.Message, StringComparison.Ordinal);
        Assert.Contains("Pigeon.SpriteBake", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Library_RefusesACatalogWithoutItsImage()
    {
        using var sheets = new TestSheets(full: true);
        File.Delete(Path.Combine(sheets.Directory, "walk@2x.png"));

        var error = Assert.Throws<DirectoryNotFoundException>(() => new SpriteLibrary(sheets.Directory));

        Assert.Contains("walk@2x.json", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0", true)]
    [InlineData("1", false)]
    [InlineData("loop", true)]
    [InlineData("once", false)]
    [InlineData("Loop", true)]
    [InlineData("Once", false)]
    public void Repeat_IsUnderstoodInBothDialects(string repeat, bool loop)
    {
        var path = _sheets.Write("fly", 1, repeat: repeat);

        using var sheet = SpriteSheet.Load(path);

        Assert.Equal(loop, sheet.Loop);
    }

    [Fact]
    public void Repeat_WithoutTheKeyIsTheOldSheetAndStillLoops()
    {
        var path = _sheets.Write("fly", 1, loop: false, repeatKey: false);

        using var sheet = SpriteSheet.Load(path);

        Assert.True(sheet.Loop);
    }

    [Fact]
    public void Repeat_UnknownValueIsAnErrorNotASilentOneShot()
    {
        // Лист от Aseprite с непривычным значением не должен молча превращаться в «без повтора»:
        // голубь прокрутил бы анимацию один раз и замер.
        var path = _sheets.Write("fly", 1, repeat: "полёт");

        var error = Assert.Throws<InvalidDataException>(() => SpriteSheet.Load(path));

        Assert.Contains("repeat", error.Message, StringComparison.Ordinal);
        Assert.Contains("fly@1x.json", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Repeat_BlankValueIsAnErrorNotASilentLoop(string repeat)
    {
        // Пустой repeat — не «как договорились цикл»: лист с пустым значением выглядит готовым,
        // а голубь крутит или замирает по вкусу загрузчика (#74).
        var path = _sheets.Write("fly", 1, repeat: repeat);

        var error = Assert.Throws<InvalidDataException>(() => SpriteSheet.Load(path));

        Assert.Contains("repeat", error.Message, StringComparison.Ordinal);
        Assert.Contains("fly@1x.json", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void Repeat_WrittenAsACount_IsUnderstood(int repeat, bool loop)
    {
        // Лист от другого генератора считает повторы числом: 0 — без конца, 1 — ровно один прогон.
        var path = _sheets.Write("fly", 1);
        Rewrite(path, root => Tag(root)["repeat"] = repeat);

        using var sheet = SpriteSheet.Load(path);

        Assert.Equal(loop, sheet.Loop);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(-1)]
    public void Repeat_CountWeCannotHonorIsAnErrorNotAGuess(int repeat)
    {
        // «Повтори ещё N раз» движок листа не умеет: молча выбрать цикл или один прогон — значит
        // поменять поведение клипа наугад (#74).
        var path = _sheets.Write("fly", 1);
        Rewrite(path, root => Tag(root)["repeat"] = repeat);

        var error = Assert.Throws<InvalidDataException>(() => SpriteSheet.Load(path));

        Assert.Contains("repeat", error.Message, StringComparison.Ordinal);
        Assert.Contains("fly@1x.json", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Repeat_NotAStringIsAnErrorNotACrash()
    {
        var path = _sheets.Write("fly", 1);
        Rewrite(path, root => Tag(root)["repeat"] = true);

        var error = Assert.Throws<InvalidDataException>(() => SpriteSheet.Load(path));

        Assert.Contains("repeat", error.Message, StringComparison.Ordinal);
        Assert.Contains("fly@1x.json", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Sheet_WithSeveralTagsNamesTheFileAndTheCount()
    {
        // Старый atlas@Nx из того же каталога — девять тегов: SingleOrDefault бросал своё
        // исключение, и внятного сообщения не было вовсе (#74).
        var path = _sheets.Write("idle", 1, tags: 2);

        var error = Assert.Throws<InvalidDataException>(() => SpriteSheet.Load(path));

        Assert.Contains("idle@1x.json", error.Message, StringComparison.Ordinal);
        Assert.Contains("2", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Sheet_WithoutTagsSaysThereAreNone()
    {
        var path = _sheets.Write("idle", 1, tags: 0);

        var error = Assert.Throws<InvalidDataException>(() => SpriteSheet.Load(path));

        Assert.Contains("idle@1x.json", error.Message, StringComparison.Ordinal);
        Assert.Contains("тег", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Sheet_ThatIsNotJsonSaysWhichFile()
    {
        using var sheets = new TestSheets(full: true);
        var path = Path.Combine(sheets.Directory, "idle@1x.json");
        File.WriteAllText(path, "{ это не json");

        var error = Assert.Throws<InvalidDataException>(() => new SpriteLibrary(sheets.Directory));

        Assert.Contains("idle@1x.json", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Sheet_ImageSmallerThanDeclaredSize_IsRefused()
    {
        var path = _sheets.Write("idle", 1, imageShrink: 4);

        var error = Assert.Throws<InvalidDataException>(() => SpriteSheet.Load(path));

        Assert.Contains("meta.size", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Sheet_FrameBeyondTheImage_IsRefusedEvenWithoutSize()
    {
        // Старый лист без meta.size: кадры всё равно не должны уходить за край картинки —
        // иначе SkiaSharp молча режет источник и часть кадра пустая.
        var path = _sheets.Write("idle", 1, imageShrink: 4, declareSize: false);

        var error = Assert.Throws<InvalidDataException>(() => SpriteSheet.Load(path));

        Assert.Contains("Кадр 2 из 2", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Sheet_SizeWithoutHeightNamesTheFieldAndTheFile()
    {
        // Неполный meta.size (лист дорисовали руками) был NullReferenceException из каста —
        // поиск начинался со стека загрузчика вместо имени файла и поля (#74).
        var path = _sheets.Write("idle", 1);
        Rewrite(path, root => Meta(root)["size"]!.AsObject().Remove("h"));

        var error = Assert.Throws<InvalidDataException>(() => SpriteSheet.Load(path));

        Assert.Contains("idle@1x.json", error.Message, StringComparison.Ordinal);
        Assert.Contains("meta.size.h", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Sheet_SizeThatIsNotANumberNamesTheFieldAndTheFile()
    {
        var path = _sheets.Write("idle", 1);
        Rewrite(path, root => Meta(root)["size"]!["w"] = "широкий");

        var error = Assert.Throws<InvalidDataException>(() => SpriteSheet.Load(path));

        Assert.Contains("idle@1x.json", error.Message, StringComparison.Ordinal);
        Assert.Contains("meta.size.w", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Sheet_SizeThatIsNotAnObjectNamesTheFieldAndTheFile()
    {
        var path = _sheets.Write("idle", 1);
        Rewrite(path, root => Meta(root)["size"] = "целый");

        var error = Assert.Throws<InvalidDataException>(() => SpriteSheet.Load(path));

        Assert.Contains("idle@1x.json", error.Message, StringComparison.Ordinal);
        Assert.Contains("meta.size", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Sheet_ImageWithoutANameNamesTheFile(string image)
    {
        var path = _sheets.Write("idle", 1);
        Rewrite(path, root => Meta(root)["image"] = image);

        var error = Assert.Throws<InvalidDataException>(() => SpriteSheet.Load(path));

        Assert.Contains("idle@1x.json", error.Message, StringComparison.Ordinal);
        Assert.Contains("meta.image", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Sheet_WithoutImageKeyNamesTheFile()
    {
        var path = _sheets.Write("idle", 1);
        Rewrite(path, root => Meta(root).Remove("image"));

        var error = Assert.Throws<InvalidDataException>(() => SpriteSheet.Load(path));

        Assert.Contains("idle@1x.json", error.Message, StringComparison.Ordinal);
        Assert.Contains("meta.image", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Library_RefusesACatalogWhoseSheetHasAnEmptyImage()
    {
        // Пустое meta.image проходило проверку каталога: «картинка рядом с листом есть» — это
        // сам каталог, он существует. Ломался лист позже, в потоке отрисовки (#74).
        using var sheets = new TestSheets(full: true);
        Rewrite(Path.Combine(sheets.Directory, "walk@2x.json"), root => Meta(root)["image"] = "");

        var error = Assert.Throws<InvalidDataException>(() => new SpriteLibrary(sheets.Directory));

        Assert.Contains("walk@2x.json", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Library_RefusesACatalogWhoseImageIsNotAString()
    {
        using var sheets = new TestSheets(full: true);
        Rewrite(Path.Combine(sheets.Directory, "walk@2x.json"), root => Meta(root)["image"] = 7);

        var error = Assert.Throws<InvalidDataException>(() => new SpriteLibrary(sheets.Directory));

        Assert.Contains("walk@2x.json", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Sheet_ThatIsAnArrayNotAnObjectNamesTheFile()
    {
        using var sheets = new TestSheets();
        var path = Path.Combine(sheets.Directory, "idle@1x.json");
        File.WriteAllText(path, "[ 1, 2, 3 ]");

        var error = Assert.Throws<InvalidDataException>(() => SpriteSheet.Load(path));

        Assert.Contains("idle@1x.json", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Sheet_WithBrokenJsonNamesTheFileWhenLoadedDirectly()
    {
        // Каталог битый лист называл, а прямое открытие — нет: наружу летел JsonReaderException,
        // и по нему было видно только, что JSON не собрался (#74).
        var path = _sheets.Write("idle", 1);
        File.WriteAllText(path, "{ это не json");

        var error = Assert.Throws<InvalidDataException>(() => SpriteSheet.Load(path));

        Assert.Contains("idle@1x.json", error.Message, StringComparison.Ordinal);
        Assert.Contains("JSON", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Sheet_FrameWithoutWidthNamesTheFrameAndTheFile()
    {
        var path = _sheets.Write("idle", 1);
        Rewrite(path, root => root["frames"]!.AsArray()[1]!["frame"]!.AsObject().Remove("w"));

        var error = Assert.Throws<InvalidDataException>(() => SpriteSheet.Load(path));

        Assert.Contains("idle@1x.json", error.Message, StringComparison.Ordinal);
        Assert.Contains("frame.w", error.Message, StringComparison.Ordinal);
        Assert.Contains("кадра 2 из 2", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Sheet_MetricThatIsNotANumberNamesTheFieldAndTheFile()
    {
        var path = _sheets.Write("idle", 1);
        Rewrite(path, root => Meta(root)["pigeon"]!["stride"] = "четыре");

        var error = Assert.Throws<InvalidDataException>(() => SpriteSheet.Load(path));

        Assert.Contains("idle@1x.json", error.Message, StringComparison.Ordinal);
        Assert.Contains("stride", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Правит JSON листа на месте: так тест описывает лист, который выдал другой генератор.</summary>
    private static void Rewrite(string path, Action<JsonObject> edit)
    {
        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        edit(root);
        File.WriteAllText(path, root.ToJsonString());
    }

    private static JsonObject Meta(JsonObject root) => root["meta"]!.AsObject();

    private static JsonObject Tag(JsonObject root) => Meta(root)["frameTags"]!.AsArray()[0]!.AsObject();
}
