using System.Diagnostics;
using System.Text;

namespace Pigeon.SpriteBake.Tests;

/// <summary>
/// Запуск запекателя как процесса: <c>dotnet …/Pigeon.SpriteBake.dll</c> из песочницы. Сборка
/// инструмента лежит соседним проектом в той же конфигурации (как писатель в
/// <c>CrashRecoveryTests</c>), поэтому тесты видят ровно тот код, который запускает человек.
/// </summary>
internal sealed class BakeProcess : IDisposable
{
    private readonly Process _process;
    private readonly StringBuilder _stderr = new();

    private BakeProcess(Process process)
    {
        _process = process;
        _process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is { } line)
            {
                lock (_stderr)
                {
                    _stderr.AppendLine(line);
                }
            }
        };
    }

    /// <summary>Стартует запекатель в <paramref name="workingDirectory"/> с этими аргументами.</summary>
    public static BakeProcess Start(string workingDirectory, params string[] arguments)
    {
        var start = new ProcessStartInfo(DotnetHost())
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,

            // Редирект дочернего процесса декодируем явно: кодовая страница консоли не должна
            // влиять на тест. Проверки при этом идут по ASCII-частям сообщений и путям.
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add(ToolPath());
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        var process = new Process { StartInfo = start };
        Assert.True(process.Start(), $"Не удалось запустить запекатель ({ToolPath()}).");
        var bake = new BakeProcess(process);
        process.BeginErrorReadLine();
        return bake;
    }

    /// <summary>Первая строка stdout — названный каталог назначения; null, если её нет за <paramref name="within"/>.</summary>
    public async Task<string?> FirstOutputLineAsync(TimeSpan within)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(within);
        try
        {
            return await _process.StandardOutput.ReadLineAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>Код возврата; null — если процесс так и не завершился, то есть запекание пошло.</summary>
    public async Task<int?> ExitCodeWithin(TimeSpan within)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(within);
        try
        {
            await _process.WaitForExitAsync(limit.Token);
            return _process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            return _process.HasExited ? _process.ExitCode : null;
        }
    }

    /// <summary>Всё, что запекатель успел сказать в stderr.</summary>
    public string StandardError
    {
        get
        {
            lock (_stderr)
            {
                return _stderr.ToString();
            }
        }
    }

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(1000);
            }
        }
        catch (InvalidOperationException)
        {
            // процесс завершился сам между проверкой и убийством
        }

        _process.Dispose();
    }

    private static string DotnetHost() =>
        Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host && File.Exists(host)
            ? host
            : "dotnet";

    /// <summary>Сборка запекателя: та же конфигурация и TFM, соседний проект в tools/.</summary>
    private static string ToolPath()
    {
        const string testProject = "Pigeon.SpriteBake.Tests";
        const string toolProject = "Pigeon.SpriteBake";
        var baseDirectory = AppContext.BaseDirectory;
        var separator = Path.DirectorySeparatorChar;
        var marker = $"{separator}tests{separator}{testProject}{separator}";
        var index = baseDirectory.LastIndexOf(marker, StringComparison.Ordinal);
        Assert.True(index >= 0, $"Не удалось вычислить путь к запекателю из {baseDirectory}.");

        var path = Path.Combine(
            baseDirectory[..index] + $"{separator}tools{separator}{toolProject}{separator}" + baseDirectory[(index + marker.Length)..],
            toolProject + ".dll");
        Assert.True(File.Exists(path), $"Запекатель не собран: {path}.");
        return path;
    }
}
