namespace Pigeon.Probe.Tests;

/// <summary>
/// Разбор аргументов пробы (#66): проба в CI пишется в файл, и молча понятый неизвестный флаг
/// оставляет в артефактах текстовый или пустой отчёт вместо JSON.
/// </summary>
public sealed class ProbeArgumentsTests
{
    [Fact]
    public void NoArguments_IsTheTextReport()
    {
        Assert.True(ProbeArguments.TryParse([], out var options, out var error));

        Assert.Null(error);
        Assert.False(options!.Json);
        Assert.False(options.X11);
        Assert.False(options.World);
    }

    [Fact]
    public void Json_IsAccepted()
    {
        Assert.True(ProbeArguments.TryParse(["--json"], out var options, out var error));

        Assert.Null(error);
        Assert.True(options!.Json);
        Assert.False(options.X11);
        Assert.False(options.World);
    }

    [Fact]
    public void EveryFlag_IsAcceptedInAnyOrder()
    {
        Assert.True(ProbeArguments.TryParse(["--world", "--x11"], out var options, out var error));

        Assert.Null(error);
        Assert.True(options!.X11);
        Assert.True(options.World);
    }

    [Fact]
    public void NearMissFlag_IsAnErrorThatNamesIt()
    {
        // Опечатка не должна тихо давать текстовый отчёт: в CI это файл, который выглядит как проба.
        Assert.False(ProbeArguments.TryParse(["--jsonn"], out var options, out var error));

        Assert.Null(options);
        Assert.Contains("--jsonn", error, StringComparison.Ordinal);
    }

    [Fact]
    public void FlagWithValue_IsAnError()
    {
        Assert.False(ProbeArguments.TryParse(["--json=report.json"], out var options, out var error));

        Assert.Null(options);
        Assert.Contains("--json=report.json", error, StringComparison.Ordinal);
    }

    [Fact]
    public void UnexpectedPositionalArgument_IsAnError()
    {
        Assert.False(ProbeArguments.TryParse(["report.json"], out var options, out var error));

        Assert.Null(options);
        Assert.Contains("report.json", error, StringComparison.Ordinal);
    }

    [Fact]
    public void ErrorListsTheKnownFlags()
    {
        ProbeArguments.TryParse(["--nope"], out _, out var error);

        Assert.NotNull(error);
        foreach (var flag in new[] { "--json", "--x11", "--world" })
        {
            Assert.Contains(flag, error, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void JsonAndWorld_AreRejected()
    {
        Assert.False(ProbeArguments.TryParse(["--json", "--world"], out var options, out var error));

        Assert.Null(options);
        Assert.Contains("--json", error, StringComparison.Ordinal);
        Assert.Contains("--world", error, StringComparison.Ordinal);
    }

    [Fact]
    public void WorldAndJson_InReverseOrder_AreRejected()
    {
        Assert.False(ProbeArguments.TryParse(["--world", "--json"], out var options, out var error));

        Assert.Null(options);
        Assert.Contains("--json", error, StringComparison.Ordinal);
        Assert.Contains("--world", error, StringComparison.Ordinal);
    }

    [Fact]
    public void JsonAndX11_AreAccepted()
    {
        Assert.True(ProbeArguments.TryParse(["--json", "--x11"], out var options, out var error));

        Assert.Null(error);
        Assert.True(options!.Json);
        Assert.True(options.X11);
        Assert.False(options.World);
    }
}
