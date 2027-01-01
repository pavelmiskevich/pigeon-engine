using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using static Pigeon.Desktop.Windows.Native;

namespace Pigeon.Desktop.Windows.Overlay;

internal static class CaptureExclusionPolicy
{
    private static readonly Version MinimumVersion = new(10, 0, 19041);
    private const int ErrorNotSupported = 50;
    private const int ErrorGenFailure = 31;

    [SupportedOSPlatform("windows")]
    public static (bool IsExcluded, int ErrorCode) Apply(IntPtr window, bool exclude) =>
        Apply(exclude, Environment.OSVersion.Version,
            value => SetWindowDisplayAffinity(window, value),
            () => ReadAffinity(window),
            Marshal.GetLastPInvokeError);

    [SupportedOSPlatform("windows")]
    public static uint? ReadAffinity(IntPtr window) =>
        GetWindowDisplayAffinity(window, out var affinity) ? affinity : null;

    internal static (bool IsExcluded, int ErrorCode) Apply(
        bool exclude, Version windowsVersion, Func<uint, bool> setAffinity, Func<uint?> getAffinity, Func<int> getLastError)
    {
        // До Windows 10 2004 система может принять флаг, но применить WDA_MONITOR (#77).
        var supported = windowsVersion >= MinimumVersion;
        var error = 0;
        if (exclude)
        {
            error = supported ? SetAndVerify(WdaExcludeFromCapture, out _) : ErrorNotSupported;
            if (error == 0)
            {
                return (true, 0);
            }
        }

        // Явное отключение или откат. При неудачном откате сообщаем ошибку последней операции.
        var resetError = SetAndVerify(WdaNone, out var actual);
        return (supported && actual == WdaExcludeFromCapture, resetError != 0 ? resetError : error);

        int SetAndVerify(uint target, out uint? observed)
        {
            var setError = setAffinity(target) ? 0 : LastError();
            observed = getAffinity();
            if (setError != 0)
            {
                return setError;
            }

            if (observed is null)
            {
                return LastError();
            }

            return observed == target ? 0 : ErrorNotSupported;
        }

        int LastError() => getLastError() is int code and not 0 ? code : ErrorGenFailure;
    }
}
