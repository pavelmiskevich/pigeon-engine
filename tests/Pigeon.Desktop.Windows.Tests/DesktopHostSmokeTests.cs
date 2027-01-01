using System.Text.Json;
using Pigeon.Desktop;

namespace Pigeon.Desktop.Windows.Tests;

public sealed class DesktopHostSmokeTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "pigeon-host-smoke-" + Guid.NewGuid().ToString("N"));

    public DesktopHostSmokeTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public async Task DesktopHost_MeasureMode_RunsLoopRendersFramesAndWritesValidJson()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("DesktopHost smoke-тест выполняется только на Windows.");
            return;
        }

        var spritesDir = FindBakedSpritesDirectory();
        var dataDir = Path.Combine(_directory, "data");
        var measurePath = Path.Combine(_directory, "measure.json");

        using var log = new HostLog(Path.Combine(dataDir, "logs"));
        var session = await PetSession.OpenAsync(dataDir, log, TimeProvider.System, cancellationToken: TestContext.Current.CancellationToken);
        try
        {
            using var measurement = new Measurement(measurePath, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(40));
            var exitCode = new DesktopHost(spritesDir, measurement, log, session).Run();

            Assert.Equal(0, exitCode);
            Assert.True(measurement.Finished);
            Assert.True(File.Exists(measurePath));

            var json = await File.ReadAllTextAsync(measurePath, TestContext.Current.CancellationToken);
            Assert.DoesNotContain("NaN", json, StringComparison.Ordinal);
            Assert.DoesNotContain("Infinity", json, StringComparison.Ordinal);

            using var document = JsonDocument.Parse(json);
            foreach (var phase in new[] { "idle", "moving", "hidden" })
            {
                var section = document.RootElement.GetProperty(phase);
                Assert.True(double.IsFinite(section.GetProperty("cpu_percent_of_one_core").GetDouble()));
                Assert.True(double.IsFinite(section.GetProperty("fps").GetDouble()));
            }
        }
        finally
        {
            await session.CloseAsync(saveFinal: false);
        }
    }

    private static string FindBakedSpritesDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "PigeonEngine.slnx")))
            {
                return Path.Combine(dir.FullName, "assets", "sprites", "pigeon-black");
            }
        }

        throw new DirectoryNotFoundException("Не найден корень репозитория (PigeonEngine.slnx).");
    }
}
