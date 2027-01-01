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
        if (!Supported || enabled == Enabled)
        {
            return;
        }

        using var key = Registry.CurrentUser.CreateSubKey(Run);
        if (enabled)
        {
            key.SetValue(Entry, Command!);
        }
        else
        {
            key.DeleteValue(Entry, throwOnMissingValue: false);
        }
    }
}

[SupportedOSPlatform("windows")]
internal sealed class DesktopControls(PetSession session, HostLog log, SimulationClock clock) : IDisposable
{
    public bool NotificationsEnabled { get; private set; }

    private const short Notifications = 18;
    private const short Language = 17;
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

        _settings = new ToolDialog(Ui.Text("Settings"), 248, 223,
            Label(-1, 10, 9, 226, 11, Ui.Text("Name")),
            Edit(Name, 10, 22, 228, session.Identity.Name),
            _startupReadable ? Check(Auto, 10, 44, 228, Ui.Text("Startup"))
                : Label(-1, 10, 44, 228, 12, Ui.Text("NoStartup")),
            Check(Developer, 10, 61, 228, Ui.Text("Developer")),
            Label(-1, 10, 81, 228, 12, Ui.Text("Quiet")),
            Button(Hour, 10, 96, 72, Ui.Text("Hour")),
            Button(Morning, 88, 96, 72, Ui.Text("Morning")),
            Button(Resume, 166, 96, 72, Ui.Text("Resume")),
            Label(-1, 10, 118, 228, 12, Ui.Text("Advisors")),
            Check(Language, 10, 133, 228, Ui.Text("English")),
            Check(Notifications, 10, 151, 228, Ui.Text("Notifications")),
            Label(Error, 10, 170, 228, 22, ""),
            Button(1, 88, 197, 72, Ui.Text("Save")),
            Button(2, 166, 197, 72, Ui.Text("Close")));
        _settings.Check(Notifications, NotificationsEnabled);
        _settings.Check(Language, Ui.English);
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
            if (command == 2)
            {
                CloseDeveloper();
                _settings?.Check(Developer, false);
            }
            else
            {
                if (command is 21 or 22 or 24)
                {
                    clock.ChangeSpeed(command - 20);
                    _lastTick = -1;
                }

                var simulation = session.Simulation;
                if (_lastTick != simulation.Tick)
                {
                    _lastTick = simulation.Tick;
                    panel.SetText(10, DeveloperReport.State(simulation, clock.Speed));
                }

                if (!ReferenceEquals(_decision, simulation.LastDecision))
                {
                    _decision = simulation.LastDecision;
                    panel.SetText(11, DeveloperReport.Scores(_decision));
                }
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
            case 1:
                Save();
                break;
            case 2:
                CloseSettings();
                break;
        }

        return null;
    }

    private void Save()
    {
        var dialog = _settings!;
        var name = dialog.GetText(Name, PetIdentity.MaxNameLength);
        if (string.IsNullOrWhiteSpace(name) || name.Length > PetIdentity.MaxNameLength)
        {
            dialog.SetText(Error, Ui.Format("NameError", PetIdentity.MaxNameLength));
            return;
        }

        try
        {
            if (session.Identity.Name != name.Trim())
            {
                session.Rename(name);
            }

            if (_startupReadable)
            {
                Startup.Change(dialog.Checked(Auto));
            }

            NotificationsEnabled = dialog.Checked(Notifications);
            var english = dialog.Checked(Language);
            if (Ui.English != english)
            {
                Ui.Save(Path.GetDirectoryName(session.DatabasePath)!, english);
                CloseDeveloper();
            }

            if (dialog.Checked(Developer))
            {
                _developer ??= new ToolDialog(Ui.Text("DeveloperTitle"), 370, 248,
                    Label(10, 10, 10, 350, 47, ""),
                    Label(-1, 10, 60, 350, 12, Ui.Text("Factors")),
                    Report(11, 10, 75, 350, 132),
                    Label(-1, 10, 225, 90, 13, Ui.Text("Speed")),
                    Button(21, 105, 222, 46, "×1"),
                    Button(22, 157, 222, 46, "×2"),
                    Button(24, 209, 222, 46, "×4"),
                    Button(2, 288, 222, 72, Ui.Text("Close")));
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
            dialog.SetText(Error, Ui.Text("SaveError"));
        }
    }

    private void CloseDeveloper()
    {
        clock.ChangeSpeed(1);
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
