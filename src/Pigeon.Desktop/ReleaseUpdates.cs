using Velopack;
using Velopack.Sources;

namespace Pigeon.Desktop;

internal static class ReleaseUpdates
{
    private const string Repository = "https://github.com/pavelmiskevich/pigeon-engine";

    /// <summary>Установленная копия загружает стабильный выпуск. Применение при следующем старте.</summary>
    public static async Task CheckAsync(HostLog log)
    {
        try
        {
            var updates = new UpdateManager(new GithubSource(Repository, null, false));
            if (!updates.IsInstalled)
            {
                return;
            }

            var release = await updates.CheckForUpdatesAsync().ConfigureAwait(false);
            if (release is not null)
            {
                await updates.DownloadUpdatesAsync(release).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (FaultBoundary.Recoverable(error))
        {
            // Не сохраняем адреса перенаправлений и параметры запросов в журнале.
            log.Warn($"Обновление недоступно ({error.GetType().Name}).");
        }
    }
}
