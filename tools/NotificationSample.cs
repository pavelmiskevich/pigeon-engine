#:property PublishAot=false
#:project ../src/Pigeon.Desktop.Windows/Pigeon.Desktop.Windows.csproj
// Отдельная проба #44. Выводит только агрегаты, без заголовков, PID, HWND и имён приложений.
using System.Diagnostics;
using Pigeon.Desktop.Windows;
using Pigeon.Desktop.Windows.Overlay;
using Pigeon.World.Desktop.Perches;

if (!OperatingSystem.IsWindows())
{
    return 2;
}

MessageLoop.EnablePerMonitorDpi();
var monitor = new WindowsDesktopEnvironment().ReadTopology().Primary;
if (monitor is null)
{
    return 3;
}

if (args.Contains("--self-test"))
{
    // Два собственных прозрачных окна. Не захватывают фокус и пропускают клики.
    using var bottom = new OverlayWindow("Pigeon.Sample.Bottom", clickThrough: true);
    using var top = new OverlayWindow("Pigeon.Sample.Top", clickThrough: true);
    var area = monitor.WorkArea;
    int Dips(int units) => (int)Math.Round(monitor.Scale * units);
    var x = area.X + area.Width - Dips(360);
    var y = area.Y + area.Height - Dips(108);
    foreach (var window in new[] { bottom, top })
    {
        window.EnsureSize(Dips(350), Dips(100));
        System.Runtime.InteropServices.Marshal.Copy(new byte[window.Width * window.Height * 4],
            0, window.Bits, window.Width * window.Height * 4);
        window.Present(x, window == bottom ? y : y - Dips(104));
    }

    MessageLoop.WaitForComposition();
    var bottomId = bottom.Handle.ToInt64();
    var topId = top.Handle.ToInt64();
    var stack = NotificationWindows.Snapshot(0, 0)
        .Where(w => w.Handle == bottomId || w.Handle == topId).ToList();
    var selected = NotificationPerches.Find(monitor, stack, 80);
    var styles = stack.Count == 2 && stack.All(w => w.NoActivate && w.Tool && w.Topmost);
    var upper = selected?.Handle == top.Handle;
    top.Hide();
    MessageLoop.WaitForComposition();
    var left = NotificationWindows.Snapshot(0, 0)
        .Where(w => w.Handle == bottomId || w.Handle == topId).ToList();
    var lower = left.Count == 1 && NotificationPerches.Find(monitor, left, 80)?.Handle == bottom.Handle;
    Console.WriteLine($"Окон — {stack.Count}, стили — {styles}, верхняя карточка — {upper}, после скрытия нижняя — {lower}.");
    return styles && upper && lower ? 0 : 1;
}

var observed = new Dictionary<long, (bool Shell, bool Tool, bool Passive, TimeSpan First, TimeSpan Last)>();
var watch = Stopwatch.StartNew();
while (watch.Elapsed < TimeSpan.FromSeconds(20))
{
    foreach (var item in NotificationWindows.Snapshot(0, 0))
    {
        if (NotificationPerches.Find(monitor, [item], 50) is null)
        {
            continue;
        }

        var now = watch.Elapsed;
        observed[item.Handle] = (item.Shell, item.Tool, item.NoActivate,
            observed.TryGetValue(item.Handle, out var before) ? before.First : now, now);
    }

    Thread.Sleep(200);
}

Console.WriteLine($"Кандидатов за 20 секунд — {observed.Count}.");
foreach (var group in observed.Values.GroupBy(v => (v.Shell, v.Tool, v.Passive)))
{
    Console.WriteLine($"CoreWindow={group.Key.Shell} TOOLWINDOW={group.Key.Tool} NOACTIVATE={group.Key.Passive} " +
        $"окон={group.Count()} наибольший интервал наблюдения={(group.Max(v => v.Last - v.First)).TotalSeconds:F1} с");
}

return 0;
