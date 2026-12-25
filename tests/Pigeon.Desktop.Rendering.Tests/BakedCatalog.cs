using System.Diagnostics;
using System.Text;

namespace Pigeon.Desktop.Rendering.Tests;

/// <summary>
/// Боевой каталог листов: набор, который запёк настоящий <c>tools/Pigeon.SpriteBake</c>, а не
/// синтетические листы теста. Сборка запекателя лежит соседним проектом в той же конфигурации
/// (как писатель в <c>CrashRecoveryTests</c>), поэтому тест видит ровно тот код, который запускает
/// человек (#74).
/// </summary>
internal sealed class BakedCatalog : IDisposable
{
    /// <summary>
    /// Запекание всего набора на трёх масштабах — не мгновенное: на медленной машине в CI ждём
    /// с запасом, иначе тест падал бы по таймауту вместо проверки листов.
    /// </summary>
    private static readonly TimeSpan UntilBake = TimeSpan.FromMinutes(10);

    private BakedCatalog(string directory) => Directory = directory;

    /// <summary>Каталог, куда запекатель положил листы.</summary>
    public string Directory { get; }

    /// <summary>Запекает полный набор во временную папку; падает, если запекатель не завершился успешно.</summary>
    public static async Task<BakedCatalog> BakeAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "pigeon-catalog", Guid.NewGuid().ToString("N"));
        var start = new ProcessStartInfo(DotnetHost())
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,

            // Вывод дочернего процесса декодируем явно: кодовая страница консоли не должна влиять
            // на тест. Проверки идут по ASCII-частям сообщений и путям.
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add(SpriteBakePath());

        // Каталог задают абсолютным путём: запекатель разбирает аргументы строго и при кривом
        // вызове выходит с кодом 2, не создавая ничего.
        start.ArgumentList.Add("--out");
        start.ArgumentList.Add(directory);

        using var process = Process.Start(start);
        Assert.True(process is not null, $"Не удалось запустить запекатель ({SpriteBakePath()}).");
        var stdout = process!.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        Assert.True(process.WaitForExit((int)UntilBake.TotalMilliseconds), $"Запекатель не завершился за {UntilBake}.");
        Assert.True(process.ExitCode == 0, await ReportAsync(process.ExitCode));

        Assert.True(File.Exists(Path.Combine(directory, "idle@1x.json")),
            $"Запекатель не оставил листов в {directory}: {await ReportAsync(process.ExitCode)}");
        return new BakedCatalog(directory);

        // Без вывода запекателя падение выглядит как «не открылся каталог», хотя сломан генератор.
        async Task<string> ReportAsync(int exitCode) =>
            $"код {exitCode}, stdout: {await stdout}, stderr: {await stderr}";
    }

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

    private static string DotnetHost() =>
        Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host && File.Exists(host)
            ? host
            : "dotnet";

    /// <summary>Сборка запекателя: та же конфигурация и TFM, соседний проект в tools/.</summary>
    private static string SpriteBakePath()
    {
        const string testProject = "Pigeon.Desktop.Rendering.Tests";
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
