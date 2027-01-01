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
internal sealed class DesktopControls(PetSession session, HostLog log, SimulationClock clock) : IDisposable
{
    private const short Name = 10;
    private const short Auto = 11;
    private const short Developer = 12;
    private const short Error = 13;
    private const short Hour = 14;
    private const short Morning = 15;
    private const short Resume = 16;
    private const short Ok = 1;
    private const short Cancel = 2;
    private const short DevState = 10;
    private const short DevScores = 11;
    private const short Speed1 = 21;
    private const short Speed2 = 22;
    private const short Speed4 = 24;
    private ToolDialog? _settings;
    private ToolDialog? _developer;
    private bool _startupReadable;
    private bool _scoresShown;
    private Pigeon.AI.Decision? _decision;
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
            Button(Ok, 88, 159, 72, "Сохранить"),
            Button(Cancel, 166, 159, 72, "Закрыть"));
        _settings.Check(Developer, _developer is not null);
        if (_startupReadable)
        {
            _settings.Check(Auto, startup);
        }

        _settings.Show();
    }

    public TimeSpan? Poll()
    {
        if (_developer is { } panel)
        {
            var command = panel.TakeCommand();
            if (command == Cancel)
            {
                CloseDeveloper();
                _settings?.Check(Developer, false);
            }
            else
            {
                if (command is Speed1 or Speed2 or Speed4)
                {
                    clock.ChangeSpeed(command - (Speed1 - 1));
                    _lastTick = -1;
                }

                RefreshDeveloper(panel);
            }
        }

        switch (_settings?.TakeCommand())
        {
            case Hour:
                return TimeSpan.FromHours(1);
            case Morning:
                return QuietMode.UntilMorning(DateTime.Now);
            case Resume:
                return TimeSpan.Zero;
            case Ok:
                Save();
                break;
            case Cancel:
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
                _developer ??= new ToolDialog("Режим разработчика", 370, 248,
                    Label(DevState, 10, 10, 350, 47, ""),
                    Label(-1, 10, 60, 350, 12, "Последнее решение · оценка и ведущие факторы · ● выбор"),
                    Report(DevScores, 10, 75, 350, 132),
                    Label(-1, 10, 225, 90, 13, "Время симуляции"),
                    Button(Speed1, 105, 222, 46, "×1"),
                    Button(Speed2, 157, 222, 46, "×2"),
                    Button(Speed4, 209, 222, 46, "×4"),
                    Button(Cancel, 288, 222, 72, "Закрыть"));
                RefreshDeveloper(_developer);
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

    private void RefreshDeveloper(ToolDialog panel)
    {
        var simulation = session.Simulation;
        if (_lastTick != simulation.Tick)
        {
            _lastTick = simulation.Tick;
            panel.SetText(DevState, DeveloperReport.State(simulation, clock.Speed));
        }

        if (!_scoresShown || !ReferenceEquals(_decision, simulation.LastDecision))
        {
            _scoresShown = true;
            _decision = simulation.LastDecision;
            panel.SetText(DevScores, DeveloperReport.Scores(_decision));
        }
    }

    private void CloseDeveloper()
    {
        clock.ChangeSpeed(1);
        _scoresShown = false;
        _decision = null;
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
