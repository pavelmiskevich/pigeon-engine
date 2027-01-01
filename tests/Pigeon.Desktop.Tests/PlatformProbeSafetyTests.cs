using System.Reflection;
using System.Runtime.InteropServices;
using Pigeon.Desktop.Linux;
using Pigeon.Desktop.Windows;

namespace Pigeon.Desktop.Tests;

/// <summary>Защита проб Linux и 32-битная обёртка Win32 GetWindowLongPtr (#116).</summary>
public sealed class PlatformProbeSafetyTests
{
    [Theory]
    [InlineData("Xft.dpi: 144", 1.5)]
    [InlineData("Xft.dpi: 96", 1.0)]
    [InlineData("foo: 1\nXft.dpi: 192\nbar: 2", 2.0)]
    [InlineData("Xft.dpi: NaN", 1.0)]
    [InlineData("Xft.dpi: Infinity", 1.0)]
    [InlineData("Xft.dpi: -Infinity", 1.0)]
    [InlineData("Xft.dpi: 1e309", 1.0)]
    [InlineData("Xft.dpi: 0", 1.0)]
    [InlineData("Xft.dpi: -96", 1.0)]
    [InlineData("Xft.dpi: abc", 1.0)]
    [InlineData("", 1.0)]
    [InlineData(null, 1.0)]
    [InlineData("Xft.dpi: NaN\nXft.dpi: 144", 1.5)]
    public void XftScale_AcceptsValidDpi_AndFallsBackOnNaNInfinityAndNonPositive(string? resources, double expected)
    {
        Assert.Equal(expected, X11ProbeParsing.ParseXftScale(resources));
    }

    [Fact]
    public void XrrMonitorInfo_LayoutMatchesNativePointerWidth()
    {
        var is64Bit = IntPtr.Size == 8;
        Assert.Equal(is64Bit ? 56 : 44, Marshal.SizeOf<XrrMonitorInfo>());
        Assert.Equal(is64Bit ? 8 : 4, Marshal.OffsetOf<XrrMonitorInfo>(nameof(XrrMonitorInfo.Primary)).ToInt32());
        Assert.Equal(is64Bit ? 20 : 16, Marshal.OffsetOf<XrrMonitorInfo>(nameof(XrrMonitorInfo.X)).ToInt32());
        Assert.Equal(is64Bit ? 24 : 20, Marshal.OffsetOf<XrrMonitorInfo>(nameof(XrrMonitorInfo.Y)).ToInt32());
        Assert.Equal(is64Bit ? 28 : 24, Marshal.OffsetOf<XrrMonitorInfo>(nameof(XrrMonitorInfo.Width)).ToInt32());
        Assert.Equal(is64Bit ? 32 : 28, Marshal.OffsetOf<XrrMonitorInfo>(nameof(XrrMonitorInfo.Height)).ToInt32());
        Assert.Equal(is64Bit ? 48 : 40, Marshal.OffsetOf<XrrMonitorInfo>(nameof(XrrMonitorInfo.Outputs)).ToInt32());
    }

    [Fact]
    public async Task WaylandCallback_CollectsIntoPerCallListSafelyInParallel_AndIgnoresBadInputs()
    {
        var tasks = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            var globals = new List<string>();
            var handle = GCHandle.Alloc(globals);
            try
            {
                var expected = new List<string>();
                for (var i = 0; i < 50; i++)
                {
                    var name = $"proto_{worker}_{i}";
                    expected.Add(name);
                    var ptr = Marshal.StringToCoTaskMemUTF8(name);
                    try
                    {
                        WaylandProbeCallback.CollectGlobal(GCHandle.ToIntPtr(handle), ptr);
                    }
                    finally
                    {
                        Marshal.FreeCoTaskMem(ptr);
                    }
                }

                Assert.Equal(expected, globals);
            }
            finally
            {
                handle.Free();
            }
        }, TestContext.Current.CancellationToken)).ToArray();

        await Task.WhenAll(tasks);

        var textPtr = Marshal.StringToCoTaskMemUTF8("wl_compositor");
        var wrongHandle = GCHandle.Alloc("not-a-list");
        try
        {
            WaylandProbeCallback.CollectGlobal(IntPtr.Zero, textPtr);
            WaylandProbeCallback.CollectGlobal(GCHandle.ToIntPtr(wrongHandle), IntPtr.Zero);
            WaylandProbeCallback.CollectGlobal(GCHandle.ToIntPtr(wrongHandle), textPtr);
        }
        finally
        {
            wrongHandle.Free();
            Marshal.FreeCoTaskMem(textPtr);
        }
    }

    [Fact]
    public void Native_ExposesGetWindowLongPtrWrapper_NotDirect64BitOnlyExport()
    {
        var wrapper = typeof(Native).GetMethod("GetWindowLongPtr", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(wrapper);
        Assert.Null(wrapper.GetCustomAttribute<DllImportAttribute>());
        Assert.Null(typeof(Native).GetMethod("GetWindowLongPtrW", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static));

        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(IntPtr.Zero, Native.GetWindowLongPtr(IntPtr.Zero, Native.GwlExStyle));
        }
    }
}
