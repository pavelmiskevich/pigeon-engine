using System.Text.Json;
using Pigeon.Desktop.Rendering;
using Pigeon.World.Desktop.Locomotion;

namespace Pigeon.Desktop.Tests;

public sealed class MeasurementAndOptionsTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "pigeon-measure-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void Measurement_DelayedStart_RunsFullPhasesWithoutNaNAndCreatesParentDirectory()
    {
        var outputPath = Path.Combine(_directory, "nested", "out", "measure.json");
        using var measurement = new Measurement(outputPath);
        var details = new Dictionary<string, object> { ["level"] = "Full" };

        var start = TimeSpan.FromSeconds(25);
        measurement.Tick(start, () => details);
        Assert.True(measurement.Resting);
        Assert.False(measurement.Moving);
        Assert.False(measurement.Hidden);

        measurement.Tick(start + TimeSpan.FromSeconds(2.9), () => details);
        Assert.True(measurement.Resting);

        measurement.Tick(start + TimeSpan.FromSeconds(3), () => details);
        Assert.True(measurement.Resting);
        Assert.False(measurement.Moving);

        measurement.Tick(start + TimeSpan.FromSeconds(17.9), () => details);
        Assert.True(measurement.Resting);

        measurement.Tick(start + TimeSpan.FromSeconds(18), () => details);
        Assert.True(measurement.Moving);
        Assert.False(measurement.Resting);

        measurement.OnFrame(start + TimeSpan.FromSeconds(18));
        measurement.OnFrame(start + TimeSpan.FromSeconds(18.016));

        measurement.Tick(start + TimeSpan.FromSeconds(32.9), () => details);
        Assert.True(measurement.Moving);

        measurement.Tick(start + TimeSpan.FromSeconds(33), () => details);
        Assert.True(measurement.Hidden);
        Assert.False(measurement.Moving);

        measurement.Tick(start + TimeSpan.FromSeconds(47.9), () => details);
        Assert.False(measurement.Finished);

        measurement.Tick(start + TimeSpan.FromSeconds(48), () => details);
        Assert.True(measurement.Finished);
        Assert.True(File.Exists(outputPath));

        var json = File.ReadAllText(outputPath);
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

    [Theory]
    [InlineData("--data", "--measure", "out.json")]
    [InlineData("--sprites", "")]
    [InlineData("--sprites", "   ")]
    [InlineData("--sprites")]
    [InlineData("--measure", "--data", "dir")]
    public void DesktopOptions_RejectsFlagAsValueAndEmptyValues(params string[] args)
    {
        Assert.False(DesktopOptions.TryParse(args, out var options, out var error));
        Assert.Null(options);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void DesktopOptions_ParsesValidArguments()
    {
        string[] args = ["--sprites", "C:\\sprites", "--data", "C:\\data", "--measure", "C:\\out.json"];

        Assert.True(DesktopOptions.TryParse(args, out var options, out var error));
        Assert.Null(error);
        Assert.Equal(new DesktopOptions("C:\\sprites", "C:\\data", "C:\\out.json"), options);
    }

    [Fact]
    public void DesktopOptions_HasSprites_RejectsMissingOrIncompleteDirectory()
    {
        var missing = Path.Combine(_directory, "missing");
        var empty = Path.Combine(_directory, "empty");
        var valid = Path.Combine(_directory, "valid");
        Directory.CreateDirectory(empty);
        Directory.CreateDirectory(valid);
        File.WriteAllText(Path.Combine(valid, "idle@1x.json"), "{}");

        Assert.False(DesktopOptions.HasSprites(null));
        Assert.False(DesktopOptions.HasSprites(""));
        Assert.False(DesktopOptions.HasSprites(missing));
        Assert.False(DesktopOptions.HasSprites(empty));
        Assert.True(DesktopOptions.HasSprites(valid));
    }

    [Fact]
    public void DesktopHost_ApplyPettedClip_DoesNotOverrideSleep()
    {
        var sleep = new StageFrame("sleep", 10, 20, 20, false, 1.0, 0, TimeSpan.FromSeconds(1), 0);
        var idle = sleep with { Clip = "idle" };
        var petted = (Since: TimeSpan.FromSeconds(5), Until: TimeSpan.FromSeconds(7.5));

        var duringSleep = DesktopHostRules.ApplyPettedClip(sleep, Gait.Stand, TimeSpan.FromSeconds(6), petted);
        var duringIdle = DesktopHostRules.ApplyPettedClip(idle, Gait.Stand, TimeSpan.FromSeconds(6), petted);
        var afterPetted = DesktopHostRules.ApplyPettedClip(idle, Gait.Stand, TimeSpan.FromSeconds(8), petted);
        var whileWalking = DesktopHostRules.ApplyPettedClip(idle, Gait.Walk, TimeSpan.FromSeconds(6), petted);

        Assert.Equal("sleep", duringSleep?.Clip);
        Assert.Equal("sit", duringIdle?.Clip);
        Assert.Equal(petted.Since, duringIdle?.ClipStarted);
        Assert.Equal("idle", afterPetted?.Clip);
        Assert.Equal("idle", whileWalking?.Clip);
    }

    [Fact]
    public void DesktopHost_ShouldSaveOnExit_ReturnsFalseForSimulationFailureAndOom()
    {
        Assert.False(DesktopHostRules.ShouldSaveOnExit(new SimulationFailedException(new InvalidOperationException())));
        Assert.False(DesktopHostRules.ShouldSaveOnExit(new OutOfMemoryException()));
        Assert.True(DesktopHostRules.ShouldSaveOnExit(new InvalidOperationException()));
    }
}
