using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using static Pigeon.Desktop.Windows.Native;

namespace Pigeon.Desktop.Windows.Overlay;

/// <summary>Немодальное системное окно. Размеры в единицах диалога с учётом шрифта и DPI.</summary>
[SupportedOSPlatform("windows")]
public sealed class ToolDialog : IDisposable
{
    private const uint Command = 0x111;
    private const uint Close = 0x10;
    private const uint WmInitDialog = 0x110;
    private const uint DialogStyle = 0x80C808C0u; // POPUP, CAPTION, SYSMENU, DS_CENTER, DS_SETFONT, DS_MODALFRAME
    private const uint ChildVisible = 0x50000000;
    private const uint TabStop = 0x10000;
    private const uint StaticNoPrefix = 0x80;
    private const uint EditStyle = 0x800080;
    private const uint AutoCheckBox = 3;
    private const uint DefaultPushButton = 1;
    private const ushort ClassButton = 0x80;
    private const ushort ClassEdit = 0x81;
    private const ushort ClassStatic = 0x82;
    private const int SwShow = 5;
    private const int SwRestore = 9;
    private static readonly List<ToolDialog> OpenDialogs = [];
    private readonly DialogProc _procedure;
    private nint _handle;
    private int _command;

    public ToolDialog(string title, short width, short height, params Control[] controls)
    {
        // DLGTEMPLATE и DLGITEMTEMPLATE. После CreateDialog память шаблона больше не нужна.
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.Unicode);
        void Text(string value) => writer.Write(Encoding.Unicode.GetBytes(value + '\0'));

        writer.Write(DialogStyle);
        writer.Write(0);
        writer.Write(checked((ushort)controls.Length));
        writer.Write(0); // x, y
        writer.Write(width);
        writer.Write(height);
        writer.Write(0); // меню и класс по умолчанию
        Text(title);
        writer.Write((short)9);
        Text("Segoe UI");

        foreach (var item in controls)
        {
            while (stream.Position % 4 != 0)
            {
                writer.Write((byte)0);
            }

            writer.Write(ChildVisible | item.Style);
            writer.Write(0);
            writer.Write(item.X);
            writer.Write(item.Y);
            writer.Write(item.Width);
            writer.Write(item.Height);
            writer.Write(item.Id);
            writer.Write(ushort.MaxValue);
            writer.Write(item.Class);
            Text(item.Text);
            writer.Write((short)0);
        }

        _procedure = Process;
        _handle = CreateDialogIndirectParamW(GetModuleHandleW(null), stream.ToArray(), 0, _procedure, 0);
        if (_handle == 0)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        OpenDialogs.Add(this);
    }

    public void Show()
    {
        ShowWindow(_handle, SwShow);
        SetForegroundWindow(_handle);
    }

    public sealed record Control(short Id, short X, short Y, short Width, short Height, string Text, ushort Class, uint Style);

    public static Control Label(short id, short x, short y, short width, short height, string text) =>
        new(id, x, y, width, height, text, ClassStatic, StaticNoPrefix);

    public static Control Edit(short id, short x, short y, short width, string text) =>
        new(id, x, y, width, 15, text, ClassEdit, TabStop | EditStyle);

    public static Control Report(short id, short x, short y, short width, short height) =>
        new(id, x, y, width, height, "", 0x81, TabStop | 0xA00844); // рамка, перенос, прокрутка, только чтение

    public static Control Check(short id, short x, short y, short width, string text) =>
        new(id, x, y, width, 13, text, ClassButton, TabStop | AutoCheckBox);

    public static Control Button(short id, short x, short y, short width, string text) =>
        new(id, x, y, width, 16, text, ClassButton, TabStop | (id == 1 ? DefaultPushButton : 0u));

    public void Activate()
    {
        if (IsIconic(_handle))
        {
            ShowWindow(_handle, SwRestore);
        }

        SetForegroundWindow(_handle);
    }

    public void SetText(int id, string text) => SetDlgItemTextW(_handle, id, text);

    public string GetText(int id, int limit)
    {
        var text = new StringBuilder(limit + 2);
        GetDlgItemTextW(_handle, id, text, text.Capacity);
        return text.ToString();
    }

    public bool Checked(int id) => IsDlgButtonChecked(_handle, id) == 1;

    public void Check(int id, bool value) => CheckDlgButton(_handle, id, value ? 1 : 0);

    public int TakeCommand()
    {
        var command = _command;
        _command = 0;
        return command;
    }

    public void Dispose()
    {
        if (OpenDialogs.Remove(this))
        {
            DestroyWindow(_handle);
            _handle = 0;
        }
    }

    internal static bool Translate(ref Message message)
    {
        foreach (var dialog in OpenDialogs)
        {
            if (IsDialogMessageW(dialog._handle, ref message))
            {
                return true;
            }
        }

        return false;
    }

    // База и хост остаются за пределами обратного вызова Win32.
    private nint Process(nint window, uint message, nint wParam, nint lParam)
    {
        if (message == Close || (message == Command && ((long)wParam >> 16) == 0))
        {
            _command = message == Close ? 2 : (int)wParam;
            return 1;
        }

        return message == WmInitDialog ? 1 : 0;
    }

    private delegate nint DialogProc(nint window, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint CreateDialogIndirectParamW(nint module, byte[] template, nint owner, DialogProc procedure, nint data);

    [DllImport("user32.dll")]
    private static extern bool IsDialogMessageW(nint dialog, ref Message message);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool SetDlgItemTextW(nint dialog, int id, string text);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetDlgItemTextW(nint dialog, int id, StringBuilder buffer, int size);

    [DllImport("user32.dll")]
    private static extern uint IsDlgButtonChecked(nint dialog, int id);

    [DllImport("user32.dll")]
    private static extern bool CheckDlgButton(nint dialog, int id, int value);
}
