namespace Pigeon.SpriteBake.Tests;

/// <summary>
/// Разбор аргументов запекателя листов (#69). Единственный ключ обязан читаться в любой
/// записи, а кривой вызов — останавливать инструмент: молчаливый переход к каталогу по
/// умолчанию перезаписывает <c>assets/sprites/pigeon-black</c>, который грузит приложение.
/// </summary>
public sealed class BakeOptionsTests
{
    [Fact]
    public void NoArguments_BakeIntoTheAssetsDirectoryTheApplicationLoads()
    {
        Assert.Equal("assets/sprites/pigeon-black", BakeOptions.DefaultOutputDirectory);
        Assert.Equal(BakeOptions.DefaultOutputDirectory, BakeOptions.Parse([]).OutputDirectory);
    }

    [Fact]
    public void Out_TakesTheCatalogFromTheNextArgument()
    {
        Assert.Equal("artifacts/sprites", BakeOptions.Parse(["--out", "artifacts/sprites"]).OutputDirectory);
    }

    [Fact]
    public void Out_TakesTheCatalogAfterEquals()
    {
        Assert.Equal("artifacts/sprites", BakeOptions.Parse(["--out=artifacts/sprites"]).OutputDirectory);
    }

    [Fact]
    public void Out_KeepsAnAbsolutePathAsIs()
    {
        var target = Path.Combine(Path.GetTempPath(), "pigeon-bake-target");

        Assert.Equal(target, BakeOptions.Parse(["--out", target]).OutputDirectory);
        Assert.Equal(target, BakeOptions.Parse(["--out=" + target]).OutputDirectory);
    }

    /// <summary>Кривые вызовы: значение не названо, ключ не тот, каталог лишний, ключ второй раз.</summary>
    public static TheoryData<string[]> BadArguments()
    {
        string[][] bad =
        [
            ["--out"],
            ["--out", "--repeat"],
            ["--out="],
            ["--out", " "],
            ["--out", "artifacts/sprites", "--out", "artifacts/other"],
            ["--out", "artifacts/sprites", "artifacts/extra"],
            ["artifacts/sprites"],
            ["--outdir", "artifacts/sprites"],
            ["--output", "artifacts/sprites"],
            ["-out", "artifacts/sprites"],
        ];

        var cases = new TheoryData<string[]>();
        foreach (var arguments in bad)
        {
            cases.Add(arguments);
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(BadArguments))]
    public void BadArguments_StopInsteadOfGuessingTheCatalog(string[] arguments)
    {
        var error = Assert.Throws<ArgumentException>(() => BakeOptions.Parse(arguments));

        Assert.False(string.IsNullOrWhiteSpace(error.Message), "Кривой вызов обязан объяснять, что не так.");
    }

    [Fact]
    public void OutWithoutValue_NamesTheKeyItMissed()
    {
        var error = Assert.Throws<ArgumentException>(() => BakeOptions.Parse(["--out"]));

        Assert.True(error.Message.Contains("--out", StringComparison.Ordinal),
            $"В сообщении нет имени ключа: {error.Message}");
    }

    [Fact]
    public void UnknownKey_NamesTheKeyItDidNotUnderstand()
    {
        var error = Assert.Throws<ArgumentException>(() => BakeOptions.Parse(["--outdir", "artifacts/sprites"]));

        Assert.True(error.Message.Contains("--outdir", StringComparison.Ordinal),
            $"В сообщении нет имени ключа: {error.Message}");
    }

    [Fact]
    public void OutTwice_IsAnError_RatherThanGuessingWhichCatalogWins()
    {
        var error = Assert.Throws<ArgumentException>(
            () => BakeOptions.Parse(["--out", "artifacts/sprites", "--out", "artifacts/other"]));

        Assert.True(error.Message.Contains("--out", StringComparison.Ordinal),
            $"В сообщении нет имени ключа: {error.Message}");
    }

    [Fact]
    public void Usage_NamesTheToolAndItsOnlyKey()
    {
        Assert.True(BakeOptions.Usage.Contains("Pigeon.SpriteBake", StringComparison.Ordinal),
            $"В употреблении нет имени инструмента: {BakeOptions.Usage}");
        Assert.True(BakeOptions.Usage.Contains("--out", StringComparison.Ordinal),
            $"В употреблении нет имени ключа: {BakeOptions.Usage}");
    }
}
