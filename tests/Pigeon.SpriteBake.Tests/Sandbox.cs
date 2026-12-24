using System.Diagnostics;
using System.Text;

namespace Pigeon.SpriteBake.Tests;

/// <summary>
/// Пустой каталог, из которого запускают запекатель: видно всё, что он создал, включая
/// посторонний <c>assets/</c>, которому там делать нечего.
/// </summary>
internal sealed class Sandbox : IDisposable
{
    public Sandbox()
    {
        Root = Path.Combine(Path.GetTempPath(), "pigeon-spritebake-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    /// <summary>Каталог, из которого запущен запекатель (он же рабочий каталог процесса).</summary>
    public string Root { get; }

    /// <summary>Путь внутри песочницы.</summary>
    public string Full(params string[] parts) => Path.Combine(new[] { Root }.Concat(parts).ToArray());

    /// <summary>Что песочница содержит: для проверок «ни одного каталога не тронуто».</summary>
    public string[] Entries() => Directory.GetFileSystemEntries(Root);

    /// <summary>Имя первого файла, появившегося в каталоге за <paramref name="within"/>; null — если не появился.</summary>
    public async Task<string?> FirstFileWithin(string directory, TimeSpan within)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(within);
        while (true)
        {
            var files = Directory.Exists(directory) ? Directory.GetFiles(directory) : [];
            if (files.Length > 0)
            {
                return Path.GetFileName(files[0]);
            }

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), limit.Token);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }
    }

    public void Dispose()
    {
        // Запекатель в момент убийства мог держать файл листа — каталог убираем с запасом.
        for (var attempt = 0; attempt < 5 && Directory.Exists(Root); attempt++)
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                Thread.Sleep(200);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(200);
            }
        }
    }
}
