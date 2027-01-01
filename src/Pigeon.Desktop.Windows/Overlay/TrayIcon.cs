using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Pigeon.Desktop.Windows.Overlay;

/// <summary>Оболочка присылает события даже скрытому окну голубя.</summary>
[SupportedOSPlatform("windows")]
public sealed class TrayIcon : IDisposable
{
    internal const uint Callback = 0x8001;
    internal static readonly uint TaskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    private readonly OverlayWindow _owner;
    private IconData _data;
    private readonly nint _icon;
    private bool _requested;

    public TrayIcon(OverlayWindow owner, string caption, byte[] png)
    {
        _owner = owner;
        _icon = CreateIconFromResourceEx(png, (uint)png.Length, true, 0x30000, 32, 32, 0);
        _data = new IconData
        {
            Size = Marshal.SizeOf<IconData>(),
            Window = owner.Handle,
            Id = 1,
            Flags = 7, // NIF_MESSAGE | NIF_ICON | NIF_TIP
            Message = Callback,
            Icon = _icon != 0 ? _icon : LoadIconW(0, 32512), // IDI_APPLICATION, общий ресурс системы
            Tip = caption,
        };
        owner.TrayMessage += OnMessage;
        Add();
    }

    public bool Available { get; private set; }

    private void Add() => Available = Shell_NotifyIconW(0, ref _data);

    private void OnMessage(uint message)
    {
        if (message == TaskbarCreated)
        {
            Add();
        }
        else
        {
            _requested = true;
        }
    }

    public void ChangeCaption(string caption)
    {
        _data.Tip = caption;
        Shell_NotifyIconW(1, ref _data);
    }

    public bool TakeRequest()
    {
        var requested = _requested;
        _requested = false;
        return requested;
    }

    public void Dispose()
    {
        if (_data.Window == 0)
        {
            return;
        }

        _owner.TrayMessage -= OnMessage;
        Shell_NotifyIconW(2, ref _data);
        _data.Window = 0;
        if (_icon != 0)
        {
            DestroyIcon(_icon);
        }

        Available = false;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct IconData
    {
        public int Size;
        public nint Window;
        public uint Id, Flags, Message;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Tip;
        public uint State, Mask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string? Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string? Title;
        public uint InfoFlags;
        public Guid Guid;
        public nint Balloon;
    }

    [DllImport("user32.dll")]
    private static extern nint CreateIconFromResourceEx(byte[] data, uint size, bool icon, uint version, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint icon);

    [DllImport("shell32.dll")]
    private static extern bool Shell_NotifyIconW(uint operation, ref IconData data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint RegisterWindowMessageW(string name);

    [DllImport("user32.dll")]
    private static extern nint LoadIconW(nint instance, nint resource);
}
