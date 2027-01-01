using Pigeon.Core;
using Pigeon.Desktop.Windows.Overlay;

namespace Pigeon.Desktop.Tests;

public sealed class DialogTests
{
    [Fact]
    public void NormalizeName_TrimsBeforeCheckingLength()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var max = new string('а', PetIdentity.MaxNameLength);
        Assert.Equal(max, DesktopControls.NormalizeName($"  {max}  "));
        Assert.Equal("Сизый", DesktopControls.NormalizeName("  Сизый  "));
        Assert.Null(DesktopControls.NormalizeName("   "));
        Assert.Null(DesktopControls.NormalizeName(null));
        Assert.Null(DesktopControls.NormalizeName(new string('а', PetIdentity.MaxNameLength + 1)));
    }

    [Fact]
    public void ReopeningTheDialog_ReleasesItsWindowAndControls()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var closed = new List<WeakReference>();
        for (var i = 0; i < 50; i++)
        {
            closed.Add(OpenAndClose());
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.All(closed, reference => Assert.False(reference.IsAlive));
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference OpenAndClose()
    {
        using var dialog = new ToolDialog("Проверка", 160, 80,
            ToolDialog.Edit(10, 10, 10, 140, "Голубь"),
            ToolDialog.Check(11, 10, 30, 140, "Режим"),
            ToolDialog.Button(2, 10, 50, 60, "Закрыть"));
        Assert.Equal("Голубь", dialog.GetText(10, 40));
        dialog.SetText(10, "Сизый");
        Assert.Equal("Сизый", dialog.GetText(10, 40));
        Assert.False(dialog.Checked(11));
        dialog.Check(11, true);
        Assert.True(dialog.Checked(11));
        return new WeakReference(dialog);
    }
}
