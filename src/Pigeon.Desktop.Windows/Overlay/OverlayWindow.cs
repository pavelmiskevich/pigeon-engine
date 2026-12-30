using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using static Pigeon.Desktop.Windows.Native;

namespace Pigeon.Desktop.Windows.Overlay;

internal static class CaptureExclusionPolicy
{
    public const uint WdaNone = 0x00000000;
    public const uint WdaExcludeFromCapture = 0x00000011;

    public static (bool IsExcluded, int ErrorCode) Apply(bool exclude, Func<uint, bool> setAffinity, Func<int> getLastError)
    {
        var target = exclude ? WdaExcludeFromCapture : WdaNone;
        if (setAffinity(target))
        {
            return (exclude, 0);
        }

        var error = getLastError();
        if (exclude)
        {
            // На Windows младше 10 2004 или без DWM вызов отказывает: откатываемся к WDA_NONE
            // и честно сообщаем, что C15 не применён (#77).
            _ = setAffinity(WdaNone);
        }

        return (false, error);
    }
}

/// <summary>
/// Окно-оверлей Windows (ТЗ §11.2, ADR-0021): layered-окно с попиксельной альфой поверх всех, без
/// фокуса, без кнопки на панели задач и в Alt-Tab. Пиксели рисует вызывающий код в
/// <see cref="Bits"/> (BGRA, premultiplied), <see cref="Present"/> выводит их в нужное место.
/// </summary>
/// <remarks>
/// Полностью прозрачные пиксели система сама пропускает для кликов. Окно с
/// <c>clickThrough</c> пропускает клики целиком — для тени, которая полупрозрачна везде.
/// Мышь над непрозрачной частью приходит событием <see cref="Pointer"/>; нажатие левой кнопки
/// захватывает мышь, чтобы перетаскивание не терялось, когда окно отстаёт от курсора. Ни клик,
/// ни захват окно не активируют: фокус остаётся у программы пользователя.
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class OverlayWindow : IDisposable
{
    private const uint WsPopup = 0x80000000;
    private const uint WmDestroy = 0x0002;
    private const uint WmMouseActivate = 0x0021;
    private const uint WmMouseMove = 0x0200;
    private const uint WmLButtonDown = 0x0201;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmCaptureChanged = 0x0215;
    private const int MaNoActivate = 3;
    private const int SwShowNoActivate = 4;
    private const uint UlwAlpha = 2;
    private const byte AcSrcAlpha = 1;
    private static readonly IntPtr IdcArrow = 32512;
    private static readonly IntPtr IdcHand = 32649;

    // Делегат оконной процедуры живёт столько же, сколько класс окна: сборщик мусора не должен его забрать.
    private static readonly WindowProc Procedure = WindowProcedure;
    private static readonly Dictionary<IntPtr, OverlayWindow> Windows = [];
    private static readonly HashSet<string> RegisteredClasses = new(StringComparer.Ordinal);

    private IntPtr _memoryDc;
    private IntPtr _bitmap;
    private bool _disposed;
    private bool _pressed;

    /// <param name="className">Класс окна: по нему окно узнаётся в пробах и при отладке.</param>
    /// <param name="handCursor">Над окном курсор — рука: голубя можно погладить и взять.</param>
    /// <param name="excludeFromCapture">Исключать окно из захвата экрана (C15, ТЗ §14; по умолчанию включено).</param>
    public OverlayWindow(string className, bool clickThrough, bool handCursor = false, bool excludeFromCapture = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(className);

        var instance = GetModuleHandleW(null);
        if (RegisteredClasses.Add(className))
        {
            var windowClass = new WindowClass
            {
                Size = (uint)Marshal.SizeOf<WindowClass>(),
                WndProc = Marshal.GetFunctionPointerForDelegate(Procedure),
                Instance = instance,
                Cursor = LoadCursorW(IntPtr.Zero, handCursor ? IdcHand : IdcArrow),
                ClassName = className,
            };
            if (RegisterClassExW(ref windowClass) == 0)
            {
                throw new InvalidOperationException($"Не удалось зарегистрировать класс окна {className}: {Marshal.GetLastPInvokeError()}.");
            }
        }

        var exStyle = WsExLayered | WsExTopmost | WsExToolWindow | WsExNoActivate | (clickThrough ? WsExTransparent : 0);
        Handle = CreateWindowExW(exStyle, className, null, WsPopup, 0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        if (Handle == IntPtr.Zero)
        {
            throw new InvalidOperationException($"Не удалось создать окно {className}: {Marshal.GetLastPInvokeError()}.");
        }

        Windows[Handle] = this;
        _memoryDc = CreateCompatibleDC(IntPtr.Zero);
        SetCaptureExclusion(excludeFromCapture);
    }

    /// <summary>Мышь над непрозрачной частью окна, а при нажатой левой кнопке — где угодно.</summary>
    public event EventHandler<PointerEventArgs>? Pointer;

    public IntPtr Handle { get; }

    public int Width { get; private set; }

    public int Height { get; private set; }

    /// <summary>Пиксели окна: BGRA, premultiplied alpha, строка — <c>Width × 4</c> байт.</summary>
    public IntPtr Bits { get; private set; }

    /// <summary>Код ошибки Win32 при последнем вызове <see cref="Present"/>. Ноль означает успех или отсутствие буфера.</summary>
    public int LastPresentError { get; private set; }

    public bool IsShown { get; private set; }

    /// <summary>Применено ли исключение окна из захвата экрана (C15, ТЗ §14).</summary>
    public bool IsExcludedFromCapture { get; private set; }

    /// <summary>Код ошибки Win32 последнего неудачного <see cref="SetCaptureExclusion"/>; 0 — успех.</summary>
    public int LastCaptureExclusionError { get; private set; }

    /// <summary>Включает или выключает исключение окна из захвата экрана (C15, #77).</summary>
    public bool SetCaptureExclusion(bool exclude)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var (excluded, error) = CaptureExclusionPolicy.Apply(
            exclude,
            affinity => SetWindowDisplayAffinity(Handle, affinity),
            Marshal.GetLastPInvokeError);
        IsExcludedFromCapture = excluded;
        LastCaptureExclusionError = error;
        return error == 0;
    }

    /// <summary>Текущий аффинитет окна по <c>GetWindowDisplayAffinity</c>.</summary>
    public uint GetDisplayAffinity()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return GetWindowDisplayAffinity(Handle, out var affinity) ? affinity : WdaNone;
    }

    /// <summary>Меняет размер буфера, если нужно; содержимое после смены размера не определено.</summary>
    public void EnsureSize(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (width == Width && height == Height)
        {
            return;
        }

        var header = new BitmapInfoHeader
        {
            Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
            Width = width,
            Height = -height,
            Planes = 1,
            BitCount = 32,
        };
        var bitmap = CreateDIBSection(_memoryDc, ref header, 0, out var bits, IntPtr.Zero, 0);
        if (bitmap == IntPtr.Zero)
        {
            throw new InvalidOperationException($"Не удалось создать буфер {width}×{height}.");
        }

        SelectObject(_memoryDc, bitmap);
        if (_bitmap != IntPtr.Zero)
        {
            DeleteObject(_bitmap);
        }

        _bitmap = bitmap;
        Bits = bits;
        Width = width;
        Height = height;
    }

    /// <summary>
    /// Выводит буфер так, что его левый верхний угол — в (<paramref name="x"/>, <paramref name="y"/>) физических пикселей экрана.
    /// Возвращает <c>false</c>, если буфер не создан или <c>UpdateLayeredWindow</c> отказал (#64); код ошибки — в <see cref="LastPresentError"/>.
    /// </summary>
    public bool Present(int x, int y)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Bits == IntPtr.Zero)
        {
            LastPresentError = 0;
            return false;
        }

        var destination = new Point { X = x, Y = y };
        var size = new Size { Width = Width, Height = Height };
        var source = new Point();
        var blend = new BlendFunction { SourceConstantAlpha = 255, AlphaFormat = AcSrcAlpha };
        if (!UpdateLayeredWindow(Handle, IntPtr.Zero, ref destination, ref size, _memoryDc, ref source, 0, ref blend, UlwAlpha))
        {
            LastPresentError = Marshal.GetLastPInvokeError();
            return false;
        }

        LastPresentError = 0;
        if (!IsShown)
        {
            ShowWindow(Handle, SwShowNoActivate);
            IsShown = true;
        }

        return true;
    }

    public void Hide()
    {
        if (IsShown)
        {
            ShowWindow(Handle, 0);
            IsShown = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Windows.Remove(Handle);
        DestroyWindow(Handle);
        if (_bitmap != IntPtr.Zero)
        {
            DeleteObject(_bitmap);
        }

        DeleteDC(_memoryDc);
        _memoryDc = IntPtr.Zero;
    }

    /// <summary>Координаты берутся у курсора, а не из сообщения: нужны экранные физические пиксели.</summary>
    private void Raise(PointerAction action)
    {
        if (Pointer is { } handler && GetCursorPos(out var point))
        {
            handler(this, new PointerEventArgs(action, point.X, point.Y));
        }
    }

    private static IntPtr WindowProcedure(IntPtr window, uint message, IntPtr wParam, IntPtr lParam)
    {
        switch (message)
        {
            case WmMouseActivate:
                return MaNoActivate;
            case WmLButtonDown when Windows.TryGetValue(window, out var overlay):
                overlay._pressed = true;
                SetCapture(window);
                overlay.Raise(PointerAction.LeftDown);
                return IntPtr.Zero;
            case WmLButtonUp when Windows.TryGetValue(window, out var overlay):
                var wasPressed = overlay._pressed;
                overlay._pressed = false;
                if (GetCapture() == window)
                {
                    ReleaseCapture();
                }

                if (wasPressed)
                {
                    overlay.Raise(PointerAction.LeftUp);
                }

                return IntPtr.Zero;
            case WmCaptureChanged when Windows.TryGetValue(window, out var overlay) && overlay._pressed:
                overlay._pressed = false;
                overlay.Raise(PointerAction.CaptureLost);
                return IntPtr.Zero;
            case WmMouseMove when Windows.TryGetValue(window, out var overlay):
                overlay.Raise(overlay._pressed ? PointerAction.Drag : PointerAction.Hover);
                return IntPtr.Zero;
            case WmRButtonUp when Windows.TryGetValue(window, out var overlay):
                overlay.Raise(PointerAction.RightUp);
                return IntPtr.Zero;
            case WmDestroy:
                return IntPtr.Zero;
            default:
                return DefWindowProcW(window, message, wParam, lParam);
        }
    }
}

/// <summary>Что сделала мышь над окном оверлея.</summary>
public enum PointerAction
{
    /// <summary>Курсор движется над окном, кнопки отпущены.</summary>
    Hover = 0,

    /// <summary>Нажата левая кнопка; мышь захвачена окном.</summary>
    LeftDown = 1,

    /// <summary>Курсор движется с нажатой левой кнопкой — над окном или нет.</summary>
    Drag = 2,

    LeftUp = 3,

    /// <summary>Захват мыши отнят системой (Alt-Tab, Ctrl+Alt+Del) до отпускания кнопки.</summary>
    CaptureLost = 4,

    RightUp = 5,
}

/// <param name="X">Курсор, физические пиксели виртуального экрана.</param>
public sealed class PointerEventArgs(PointerAction action, int x, int y) : EventArgs
{
    public PointerAction Action { get; } = action;

    public int X { get; } = x;

    public int Y { get; } = y;
}

internal static class TopmostPolicy
{
    public const string PopupMenuClass = "#32768";

    private const int ObjIdWindow = 0;

    public static bool ShouldIgnoreEvent(
        bool suspended, int objectId, IntPtr window, IReadOnlyList<IntPtr> ownWindows, uint eventThread, uint ownerThread) =>
        suspended
        || objectId != ObjIdWindow
        || window == IntPtr.Zero
        || (ownerThread != 0 && eventThread == ownerThread)
        || ownWindows.Contains(window);

    public static bool ShouldIgnoreWindow(IntPtr window, IntPtr rootWindow, string? className) =>
        rootWindow != window || string.Equals(className, PopupMenuClass, StringComparison.Ordinal);
}

/// <summary>
/// Держит окна голубя над другими окнами «поверх всех» (находка пробы #44): Windows ставит выше
/// то topmost-окно, что показано последним, и всплывающее уведомление накрывало голубя. Когда
/// показывается чужое topmost-окно, наши окна поднимаются наверх — без кражи фокуса.
/// </summary>
/// <remarks>
/// Окна оболочки (системные уведомления, «Пуск») живут в отдельном слое выше любых topmost-окон,
/// туда обычному приложению не попасть. Хук работает вне контекста процесса: события приходят
/// через очередь сообщений потока, создавшего хук, поэтому поток должен её прокачивать.
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class TopmostKeeper : IDisposable
{
    private const uint EventSystemForegroundId = 0x0003;
    private const uint EventObjectShow = 0x8002;
    private const uint GaRoot = 2;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private static readonly IntPtr HwndTopmost = -1;

    private readonly IntPtr[] _windows;
    private readonly WinEventProc _callback;
    private readonly IntPtr _showHook;
    private readonly IntPtr _foregroundHook;
    private readonly uint _ownerThread;
    private int _suspendDepth;

    /// <param name="bottomToTop">Наши окна снизу вверх: тень, затем голубь.</param>
    public TopmostKeeper(params IntPtr[] bottomToTop)
    {
        _windows = bottomToTop;
        _ownerThread = GetCurrentThreadId();
        _callback = OnEvent;
        const uint flags = WinEventOutOfContext | WinEventSkipOwnProcess;
        _showHook = SetWinEventHook(EventObjectShow, EventObjectShow, IntPtr.Zero, _callback, 0, 0, flags);
        _foregroundHook = SetWinEventHook(EventSystemForegroundId, EventSystemForegroundId, IntPtr.Zero, _callback, 0, 0, flags);
    }

    /// <summary>Сколько раз окна поднимались — для замера.</summary>
    public int Raises { get; private set; }

    public bool IsSuspended => _suspendDepth > 0;

    /// <summary>
    /// Приостанавливает подъём окон на время модального меню (#114), чтобы оверлей не перекрывал
    /// собственное контекстное меню даже при появлении чужих topmost-окон.
    /// </summary>
    public IDisposable Suspend()
    {
        _suspendDepth++;
        return new SuspendScope(this);
    }

    public void Raise()
    {
        foreach (var window in _windows)
        {
            SetWindowPos(window, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpNoOwnerZOrder);
        }

        Raises++;
    }

    public void Dispose()
    {
        if (_showHook != IntPtr.Zero)
        {
            UnhookWinEvent(_showHook);
        }

        if (_foregroundHook != IntPtr.Zero)
        {
            UnhookWinEvent(_foregroundHook);
        }
    }

    private void OnEvent(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint thread, uint time)
    {
        if (TopmostPolicy.ShouldIgnoreEvent(IsSuspended, objectId, window, _windows, thread, _ownerThread)
            || TopmostPolicy.ShouldIgnoreWindow(window, GetAncestor(window, GaRoot), ReadClassName(window)))
        {
            return;
        }

        if ((GetWindowLongPtr(window, GwlExStyle).ToInt64() & WsExTopmost) != 0 || eventType == EventSystemForegroundId)
        {
            Raise();
        }
    }

    private static string? ReadClassName(IntPtr window)
    {
        var buffer = new char[64];
        var length = GetClassName(window, buffer, buffer.Length);
        return length > 0 ? new string(buffer, 0, length) : null;
    }

    private sealed class SuspendScope(TopmostKeeper keeper) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            keeper._suspendDepth--;
        }
    }
}

internal static class DpiAwarenessCheck
{
    public static void EnsurePerMonitorV2(bool setSucceeded, bool alreadyPerMonitorV2, int win32Error, int currentAwareness)
    {
        if (setSucceeded || alreadyPerMonitorV2)
        {
            return;
        }

        var mode = currentAwareness switch
        {
            0 => "Unaware",
            1 => "SystemAware",
            2 => "PerMonitorAware",
            _ => $"Unknown({currentAwareness})",
        };
        throw new InvalidOperationException(
            $"Не удалось включить Per-Monitor DPI V2 (код Win32 {win32Error}, фактический режим процесса: {mode}).");
    }
}

/// <summary>Очередь сообщений потока окон: прокачка и ожидание без опроса.</summary>
[SupportedOSPlatform("windows")]
public static class MessageLoop
{
    private const uint PmRemove = 1;
    private const uint WmQuit = 0x0012;
    private const uint QsAllInput = 0x04FF;
    private const uint MwmoInputAvailable = 0x0004;

    /// <summary>
    /// Включает Per-Monitor DPI V2 до создания окон: координаты в физических пикселях каждого
    /// монитора (#64). Если система отказала и процесс не в Per-Monitor V2 — явная ошибка запуска.
    /// </summary>
    public static void EnablePerMonitorDpi()
    {
        if (SetProcessDpiAwarenessContext(DpiAwarenessContextPerMonitorAwareV2))
        {
            return;
        }

        var error = Marshal.GetLastPInvokeError();
        var current = GetThreadDpiAwarenessContext();
        var alreadyV2 = AreDpiAwarenessContextsEqual(current, DpiAwarenessContextPerMonitorAwareV2);
        var awareness = GetAwarenessFromDpiAwarenessContext(current);
        DpiAwarenessCheck.EnsurePerMonitorV2(setSucceeded: false, alreadyV2, error, awareness);
    }

    /// <summary>Обрабатывает все сообщения в очереди; false — пришёл WM_QUIT.</summary>
    public static bool Pump()
    {
        while (PeekMessageW(out var message, IntPtr.Zero, 0, 0, PmRemove))
        {
            if (message.Id == WmQuit)
            {
                return false;
            }

            TranslateMessage(ref message);
            DispatchMessageW(ref message);
        }

        return true;
    }

    /// <summary>
    /// Спит до <paramref name="timeout"/> или до первого сообщения — что раньше. Отрицательный
    /// интервал считается нулевым: вызывающий сам следит, чтобы не просыпаться в прошлом, иначе
    /// цикл крутится без пауз (#48, см. <c>FramePacing</c>).
    /// </summary>
    public static void Wait(TimeSpan timeout)
    {
        var milliseconds = (uint)Math.Clamp(timeout.TotalMilliseconds, 0, 10_000);
        MsgWaitForMultipleObjectsEx(0, IntPtr.Zero, milliseconds, QsAllInput, MwmoInputAvailable);
    }

    public static void Quit() => PostQuitMessage(0);

    /// <summary>Ждёт следующей композиции DWM — темп кадров анимации по частоте экрана.</summary>
    public static void WaitForComposition() => DwmFlush();

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();
}
