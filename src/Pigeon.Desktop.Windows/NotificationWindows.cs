using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Pigeon.World.Desktop.Perches;
using static Pigeon.Desktop.Windows.Native;

namespace Pigeon.Desktop.Windows;

[SupportedOSPlatform("windows")]
public static class NotificationWindows
{
    public static bool RecentlyActive()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info) && unchecked(GetTickCount() - info.Time) < 60_000;
    }

    public static IReadOnlyList<NotificationWindow> Snapshot(nint pigeon, nint shadow)
    {
        var windows = new List<NotificationWindow>();
        var name = new char[96];
        EnumWindows((handle, _) =>
        {
            if (handle == pigeon || handle == shadow || !IsWindowVisible(handle) || IsIconic(handle))
            {
                return true;
            }

            var style = IntPtr.Size == 8 ? GetWindowLongPtrW(handle, GwlExStyle).ToInt64() : GetWindowLongW(handle, GwlExStyle);
            if ((style & WsExTopmost) == 0 ||
                DwmGetWindowAttributeInt(handle, DwmwaCloaked, out var cloaked, sizeof(int)) != 0 || cloaked != 0 ||
                DwmGetWindowAttribute(handle, DwmwaExtendedFrameBounds, out var r, Marshal.SizeOf<Rect>()) != 0)
            {
                return true;
            }

            var length = GetClassName(handle, name, name.Length);
            var shell = name.AsSpan(0, length).SequenceEqual("Windows.UI.Core.CoreWindow");
            windows.Add(new NotificationWindow(handle.ToInt64(), new PixelBox(r.Left, r.Top, r.Right, r.Bottom),
                true, (style & WsExToolWindow) != 0, (style & WsExNoActivate) != 0, shell));
            return true;
        }, 0);
        return windows;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowLongW(nint window, int index);
}
