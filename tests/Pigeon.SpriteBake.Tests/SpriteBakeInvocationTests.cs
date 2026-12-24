namespace Pigeon.SpriteBake.Tests;

/// <summary>
/// Вызов запекателя целиком (#69): кривые аргументы останавливают инструмент до первого
/// созданного каталога, а указанный каталог — ровно тот, что попросили.
/// </summary>
/// <remarks>
/// Каталог назначения задают абсолютным путём и сверяют конец строки назначения: так проверки
/// не зависят ни от кодовой страницы консоли, ни от того, что <c>getcwd</c> раскрывает
/// синоптические ссылки в системном каталоге временных файлов (macOS).
/// </remarks>
public sealed class SpriteBakeInvocationTests
{
    /// <summary>Ошибка — это код возврата, а не результат запекания: ждём недолго.</summary>
    private static readonly TimeSpan UntilExit = TimeSpan.FromSeconds(30);

    /// <summary>Строка о назначении каталога идёт первым делом, до запекания.</summary>
    private static readonly TimeSpan UntilNamed = TimeSpan.FromMinutes(2);

    /// <summary>Первый лист — единственное доказательство, что пишут туда, куда просили.</summary>
    private static readonly TimeSpan UntilSheet = TimeSpan.FromMinutes(3);

    /// <summary>Каталог по умолчанию — его грузит приложение.</summary>
    private static readonly string AssetsPath = Path.Combine("assets", "sprites", "pigeon-black");

    [Fact]
    public async Task OutWithoutValue_ExitsWithTwo_AndCreatesNoCatalog()
    {
        using var sandbox = new Sandbox();
        using var bake = BakeProcess.Start(sandbox.Root, "--out");

        Assert.Equal(2, await bake.ExitCodeWithin(UntilExit));
        Assert.True(bake.StandardError.Contains("--out", StringComparison.Ordinal),
            $"В stderr нет имени ключа: {bake.StandardError}");
        Assert.True(bake.StandardError.Contains("Pigeon.SpriteBake", StringComparison.Ordinal),
            $"В stderr нет строки употребления: {bake.StandardError}");
        Assert.Empty(sandbox.Entries());
    }

    [Fact]
    public async Task UnknownKey_ExitsWithTwo_BeforeTheFirstCatalog()
    {
        using var sandbox = new Sandbox();
        using var bake = BakeProcess.Start(sandbox.Root, "--out", "artifacts/sprites", "--force");

        Assert.Equal(2, await bake.ExitCodeWithin(UntilExit));
        Assert.True(bake.StandardError.Contains("--force", StringComparison.Ordinal),
            $"В stderr нет имени неизвестного ключа: {bake.StandardError}");
        Assert.Empty(sandbox.Entries());
    }

    [Fact]
    public async Task Out_BakesIntoTheAskedCatalog_AndLeavesAssetsAlone()
    {
        using var sandbox = new Sandbox();
        using var bake = BakeProcess.Start(sandbox.Root, "--out", "artifacts/sprites");

        await AssertTargetIsNamed(bake, sandbox.Full("artifacts", "sprites"));
        await AssertSheetLandsIn(bake, sandbox, "artifacts/sprites");
        Assert.False(Directory.Exists(sandbox.Full("assets")),
            "Боевой assets затронут, хотя листы просили в другой каталог.");
    }

    [Fact]
    public async Task OutWithEquals_BakesIntoTheAskedCatalog()
    {
        using var sandbox = new Sandbox();
        using var bake = BakeProcess.Start(sandbox.Root, "--out=artifacts/sprites");

        await AssertTargetIsNamed(bake, sandbox.Full("artifacts", "sprites"));
        await AssertSheetLandsIn(bake, sandbox, "artifacts/sprites");
    }

    [Fact]
    public async Task NoArguments_StillBakeIntoTheAssetsDirectory()
    {
        using var sandbox = new Sandbox();
        using var bake = BakeProcess.Start(sandbox.Root);

        await AssertTargetIsNamed(bake, sandbox.Full(AssetsPath));
        await AssertSheetLandsIn(bake, sandbox, AssetsPath);
    }

    /// <summary>Первая строка запекателя — абсолютный путь назначения, ровно тот, что просили.</summary>
    private static async Task AssertTargetIsNamed(BakeProcess bake, string expected)
    {
        var named = await bake.FirstOutputLineAsync(UntilNamed);

        Assert.True(!string.IsNullOrEmpty(named),
            $"Запекатель не назвал каталог {expected}. stderr: {bake.StandardError}");
        Assert.EndsWith(expected, named, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Первый лист в названном каталоге: каталог создаётся ещё до записи, поэтому только
    /// появившийся файл доказывает, что листы идут именно сюда.
    /// </summary>
    private static async Task AssertSheetLandsIn(BakeProcess bake, Sandbox sandbox, string asked)
    {
        var sheet = await sandbox.FirstFileWithin(sandbox.Full(asked), UntilSheet);

        Assert.True(sheet is not null,
            $"В {asked} так и не появился ни один лист. stderr: {bake.StandardError}");
    }
}
