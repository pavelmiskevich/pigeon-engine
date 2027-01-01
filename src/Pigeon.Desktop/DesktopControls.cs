using System.Runtime.Versioning;
using Microsoft.Win32;
using Pigeon.Core;
using Pigeon.Desktop.Windows.Overlay;
using static Pigeon.Desktop.Windows.Overlay.ToolDialog;

namespace Pigeon.Desktop;

[SupportedOSPlatform("windows")]
internal static class Startup
{
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Entry = "Pigeon.Desktop";

    private static string? Command => Environment.ProcessPath is { } path &&
        Path.GetFileName(path).Equals("Pigeon.Desktop.exe", StringComparison.OrdinalIgnoreCase)
        ? $"\"{path}\"" : null;

    public static bool Supported => Command is { Length: <= 260 };

    public static bool Enabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(Run);
            return Supported && string.Equals(key?.GetValue(Entry) as string, Command, StringComparison.OrdinalIgnoreCase);
        }
    }

    public static void Change(bool enabled)
    {
        if (!Supported)
        {
            return;
        }

        if (enabled)
        {
            if (Enabled)
            {
                return;
            }

            using var key = Registry.CurrentUser.CreateSubKey(Run);
            key.SetValue(Entry, Command!);
        }
        else
        {
            // Удаляем запись даже если путь в реестре отличается от текущего.
            using var key = Registry.CurrentUser.OpenSubKey(Run, writable: true);
            key?.DeleteValue(Entry, throwOnMissingValue: false);
        }
    }
}

[SupportedOSPlatform("windows")]
internal sealed class DesktopControls(PetSession session, HostLog log) : IDisposable
{
    private const short Name = 10;
    private const short Auto = 11;
    private const short Developer = 12;
    private const short Error = 13;
    private const short Hour = 14;
    private const short Morning = 15;
    private const short Resume = 16;
    private ToolDialog? _settings;
    private ToolDialog? _developer;
    private bool _startupReadable;
    private long _lastTick = -1;

    public void Show()
    {
        if (_settings is not null)
        {
            _settings.Activate();
            return;
        }

        _startupReadable = false;
        var startup = false;
        try
        {
            startup = Startup.Enabled;
            _startupReadable = Startup.Supported;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            log.Warn("Автозапуск недоступен.", error);
        }

        _settings = new ToolDialog("Настройки голубя", 248, 185,
            Label(-1, 10, 9, 226, 11, "Имя голубя"),
            Edit(Name, 10, 22, 228, session.Identity.Name),
            _startupReadable ? Check(Auto, 10, 44, 228, "Запускать при входе в Windows")
                : Label(-1, 10, 44, 228, 12, "Автозапуск недоступен"),
            Check(Developer, 10, 61, 228, "Режим разработчика до закрытия окна"),
            Label(-1, 10, 81, 228, 12, "Тишина (применяется сразу)"),
            Button(Hour, 10, 96, 72, "На час"),
            Button(Morning, 88, 96, 72, "До утра"),
            Button(Resume, 166, 96, 72, "Отменить"),
            Label(-1, 10, 118, 228, 12, "Советники отключены"),
            Label(Error, 10, 132, 228, 22, ""),
            Button(1, 88, 159, 72, "Сохранить"),
            Button(2, 166, 159, 72, "Закрыть"));
        _settings.Check(Developer, _developer is not null);
        if (_startupReadable)
        {
            _settings.Check(Auto, startup);
        }

        _settings.Show();
    }

    public TimeSpan? Poll()
    {
        if (_developer?.TakeCommand() == 2)
        {
            CloseDeveloper();
            _settings?.Check(Developer, false);
        }

        if (_developer is not null && _lastTick != session.Simulation.Tick)
        {
            _lastTick = session.Simulation.Tick;
            _developer.SetText(10, $"Тик {_lastTick} · {session.Simulation.Pigeon.Intent}");
        }

        switch (_settings?.TakeCommand())
        {
            case Hour:
                return TimeSpan.FromHours(1);
            case Morning:
                return QuietMode.UntilMorning(DateTime.Now);
            case Resume:
                return TimeSpan.Zero;
            case 1:
                Save();
                break;
            case 2:
                CloseSettings();
                break;
        }

        return null;
    }

    internal static string? NormalizeName(string? raw)
    {
        var trimmed = raw?.Trim();
        return string.IsNullOrEmpty(trimmed) || trimmed.Length > PetIdentity.MaxNameLength ? null : trimmed;
    }

    private void Save()
    {
        var dialog = _settings!;
        var name = NormalizeName(dialog.GetText(Name, PetIdentity.MaxNameLength + 32));
        if (name is null)
        {
            dialog.SetText(Error, $"Введите имя длиной от 1 до {PetIdentity.MaxNameLength} символов.");
            return;
        }

        try
        {
            if (session.Identity.Name != name)
            {
                session.Rename(name);
            }

            if (_startupReadable)
            {
                Startup.Change(dialog.Checked(Auto));
            }

            if (dialog.Checked(Developer))
            {
                _developer ??= new ToolDialog("Режим разработчика", 208, 60,
                    Label(10, 10, 10, 188, 18, ""), Button(2, 126, 34, 72, "Закрыть"));
                _developer.Show();
            }
            else
            {
                CloseDeveloper();
            }

            CloseSettings();
        }
        catch (Exception error) when (FaultBoundary.Recoverable(error))
        {
            log.Warn("Настройки сохранены не полностью.", error);
            dialog.SetText(Error, "Не всё удалось сохранить. Проверьте журнал.");
        }
    }

    private void CloseDeveloper()
    {
        _developer?.Dispose();
        _developer = null;
        _lastTick = -1;
    }

    private void CloseSettings()
    {
        _settings?.Dispose();
        _settings = null;
    }

    public void Dispose()
    {
        CloseDeveloper();
        CloseSettings();
    }
}
