using System.Diagnostics;
using System.Runtime.Versioning;
using Pigeon.Common.Randomness;
using Pigeon.Common.Time;
using Pigeon.Desktop.Rendering;
using Pigeon.Desktop.Windows;
using Pigeon.Desktop.Windows.Overlay;
using Pigeon.Simulation;
using Pigeon.World.Desktop.Capabilities;
using Pigeon.World.Desktop.Interaction;
using Pigeon.World.Desktop.Locomotion;
using Pigeon.World.Desktop.Screen;

namespace Pigeon.Desktop;

/// <summary>Монотонные часы хоста для симуляции (ТЗ §3.3: в ядре — только через IClock).</summary>
internal sealed class StopwatchClock : IClock
{
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();

    public TimeSpan Elapsed => _stopwatch.Elapsed;
}

/// <summary>
/// Голубь на Desktop Windows (M1.4–M1.6): проба, мир L2, симуляция, локомоция, окна оверлея и
/// мышь в одном потоке. Пока голубь стоит, окно перерисовывается только при смене кадра, и процесс
/// спит до следующего события; в движении кадры идут 60 раз в секунду (ТЗ §37).
/// </summary>
/// <remarks>
/// Ошибка кадра не убивает голубя (#52): цикл пишет её в журнал хоста и пробует снова, а после
/// <see cref="FaultBoundary.GiveUpAfter"/> неудач подряд выходит с кодом 3. Ошибка симуляции —
/// сразу выход: её состояние после упавшего тика не согласовано.
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class DesktopHost(string spritesDirectory, Measurement? measurement, HostLog log, PetSession session, bool showInScreenCapture = false)
{
    private static readonly TimeSpan WorldRefresh = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan UnusedClip = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MovingFrame = TimeSpan.FromMilliseconds(1000.0 / 60);

    /// <summary>Дольше этого цикл не спит, даже если кадр не меняется: симуляция догонит время.</summary>
    private static readonly TimeSpan LongestSleep = TimeSpan.FromMilliseconds(500);

    /// <summary>Пока курсор рядом, он опрашивается чаще: голубь следит за ним без задержки (ТЗ §8.2).</summary>
    private static readonly TimeSpan CursorNearSleep = TimeSpan.FromMilliseconds(100);

    /// <summary>Сколько поглаженный голубь сидит довольный.</summary>
    private static readonly TimeSpan PettedFor = TimeSpan.FromSeconds(2.5);

    /// <summary>«Тихо на час» из меню голубя (#31).</summary>
    private static readonly TimeSpan QuietHour = TimeSpan.FromHours(1);

    /// <summary>Середина голубя над лапами, логические пиксели экрана: до неё считается расстояние до курсора.</summary>
    private const double BodyMiddle = 20;

    private const int MenuQuietHour = 1;
    private const int MenuQuit = 2;
    private const int MenuQuietMorning = 3;
    private const int MenuSettings = 4;
    private const int MenuVisibility = 5;

    public int Run()
    {
        MessageLoop.EnablePerMonitorDpi();

        var probe = new WindowsCapabilityProbe().Probe();
        var world = new DesktopWorld(new WindowsDesktopEnvironment(), probe.Checks);
        world.Refresh();

        var clock = new StopwatchClock();
        // Голубь из хранилища (#33): родился при первом запуске или восстановлен из снимка.
        var seed = session.Identity.Seed;
        var simulation = session.Simulation;
        simulation.AttachWorld(world);
        var simulationClock = new SimulationClock(clock);
        var driver = new SimulationDriver(simulationClock, simulation);
        var settings = LocomotionSettings.Default;
        var locomotion = new DesktopLocomotion(world, new Pcg32(seed, 0x10C0), settings);

        using var sprites = new SpriteLibrary(spritesDirectory);
        using var shadow = new OverlayWindow("PigeonShadow", clickThrough: true, excludeFromCapture: !showInScreenCapture);
        using var pigeon = new OverlayWindow("PigeonOverlay", clickThrough: false, handCursor: true, excludeFromCapture: !showInScreenCapture);
        if (showInScreenCapture)
        {
            log.Info("Показ голубя в записях экрана включён (--show-in-capture).");
        }
        else if (!pigeon.IsExcludedFromCapture || !shadow.IsExcludedFromCapture)
        {
            var affinityError = !pigeon.IsExcludedFromCapture ? pigeon.LastCaptureExclusionError : shadow.LastCaptureExclusionError;
            log.Warn($"Исключение из захвата экрана (C15) не применено (код Win32 {affinityError}): голубь виден на записи экрана.");
        }
        using var keeper = new TopmostKeeper(shadow.Handle, pigeon.Handle);
        using var tray = measurement is null ? new TrayIcon(pigeon, Ui.Format("Tray", world.Level), PigeonRenderer.Icon(sprites.Get("idle", 1, clock.Elapsed))) : null;
        using var controls = new DesktopControls(session, log, simulationClock);
        var visits = new NotificationVisits(pigeon.Handle, shadow.Handle, seed);
        var english = Ui.English;
        var pointer = new Queue<PointerEventArgs>();
        pigeon.Pointer += (_, e) => pointer.Enqueue(e);
        using var renderer = new PigeonRenderer(pigeon, shadow);

        // Курсор вдали от голубя — только при C7 (ТЗ §8.2); над голубем жесты работают всегда.
        var cursorKnown = probe.Checks.Any(c => c.Capability == Capability.GlobalCursor && c.IsUsable);
        var gestures = new PointerGestures();
        var petted = (Since: TimeSpan.Zero, Until: TimeSpan.Zero);

        // Тишина (#31): ручная из меню и автоматическая при полноэкранном приложении (C14). В
        // замере полный экран не опрашивается: замер не должен зависеть от того, что открыто.
        var fullscreenKnown = measurement is null && probe.Checks.Any(c => c.Capability == Capability.FullscreenDetection && c.IsUsable);
        var quiet = new QuietMode();
        quiet.Update(clock.Elapsed, fullscreenKnown && FullscreenState.Read());
        if (simulation.IsQuietPlanned != quiet.IsQuiet)
        {
            // Голубь из снимка затих в прошлом запуске, а тишины больше нет — или наоборот. Сверка
            // с ожидающим состоянием (#92, ревью): снимок мог сохраниться между подачей
            // QuietChanged и ближайшим тиком.
            Announce(quiet, simulation, log);
        }

        // Смена тишины (#31). На входе, пока окно не скрыто, тишина забирает себе локомоцию,
        // жесты и мышь (#92, ревью): очередь указателя больше не наша, несённого голубя тишина
        // отпускает с парным UserDropped, летящего — усаживает посреди перелёта, без ложного
        // отчёта об исполнении и на том же мониторе, где застала.
        void AnnounceQuiet()
        {
            Announce(quiet, simulation, log);
            if (!quiet.IsQuiet)
            {
                return;
            }

            pointer.Clear();
            var here = locomotion.Body;
            gestures.Cancel(here.X, here.Y);
            if (locomotion.IsHeld)
            {
                simulation.Submit(new UserDropped());
            }

            locomotion.StopForQuiet(clock.Elapsed);
        }

        void SetQuiet(TimeSpan duration)
        {
            if (quiet.QuietFor(duration, clock.Elapsed))
            {
                AnnounceQuiet();
            }
        }

        bool Menu(int x, int y)
        {
            MenuItem?[] items =
            [
                new MenuItem(MenuVisibility, quiet.IsQuiet ? Ui.Text("Show") : Ui.Text("Hide"),
                    tray is { Available: true } && quiet.Reason != QuietReason.Fullscreen),
                new MenuItem(MenuQuietHour, Ui.Text("QuietHour")),
                new MenuItem(MenuQuietMorning, Ui.Text("QuietMorning")),
                null,
                new MenuItem(MenuSettings, Ui.Text("OpenSettings")),
                new MenuItem(MenuQuit, Ui.Text("Quit")),
            ];
            int? choice;
            using (keeper.Suspend())
            {
                choice = PopupMenu.Show(pigeon.Handle, x, y, items);
            }

            switch (choice)
            {
                case MenuVisibility:
                    if (quiet.IsQuiet)
                    {
                        SetQuiet(TimeSpan.Zero);
                    }
                    else if (quiet.Hide(clock.Elapsed))
                    {
                        AnnounceQuiet();
                    }

                    break;
                case MenuQuietHour:
                    SetQuiet(QuietHour);
                    break;
                case MenuQuietMorning:
                    SetQuiet(QuietMode.UntilMorning(DateTime.Now));
                    break;
                case MenuSettings:
                    controls.Show();
                    break;
                case MenuQuit:
                    return false;
            }

            return true;
        }

        var stage = new PigeonStage(settings.SizeOnScreen);
        var player = new ClipPlayer();
        var lastRefresh = clock.Elapsed;
        var lastLoop = clock.Elapsed;
        var measuredWalk = 0.0;
        StageFrame? shown = null;
        var shownFrame = -1;
        var schedule = new FrameSchedule(MovingFrame);
        var firstFrame = true;

        var faults = new FaultBoundary(log);
        var presentFailures = new PresentFailureTracker(log);

        log.Info($"Мир: уровень {world.Level}, мониторов {world.Topology.Monitors.Count}.");
        Console.WriteLine(Ui.Format("Ready", world.PigeonMonitor, world.Level));

        while (MessageLoop.Pump())
        {
            try
            {
                if (controls.Poll() is { } duration)
                {
                    SetQuiet(duration);
                }

                if (english != Ui.English)
                {
                    english = Ui.English;
                    tray?.ChangeCaption(Ui.Format("Tray", world.Level));
                }

                if (tray?.TakeRequest() == true && CursorPosition.Read() is { } at && !Menu(at.X, at.Y))
                {
                    return 0;
                }

                var now = clock.Elapsed;
                if (now - lastRefresh >= WorldRefresh)
                {
                    lastRefresh = now;
                    var changes = world.Refresh();
                    foreach (var displaced in changes.OfType<PigeonDisplaced>())
                    {
                        simulation.Submit(new FootingLost(displaced.Reason));
                    }

                    Report(locomotion.OnWorldChanged(changes, now, quiet.IsQuiet), simulation);

                    if (quiet.Update(now, fullscreenKnown && FullscreenState.Read()))
                    {
                        AnnounceQuiet();
                    }
                }

                if (quiet.IsQuiet)
                {
                    // Скрытому окну остаётся только WM_CAPTURECHANGED — жесты сброшены на входе,
                    // очередь чистим, чтобы тычки и меню не жили до пробуждения (#92, ревью).
                    pointer.Clear();
                }
                else
                {
                    while (pointer.TryDequeue(out var input))
                    {
                        foreach (var gesture in Recognize(gestures, input, now))
                        {
                            Interact(gesture, locomotion, simulation, now, ref petted);
                        }

                        if (input.Action == PointerAction.RightUp)
                        {
                            if (!Menu(input.X, input.Y))
                            {
                                return 0;
                            }

                            // Меню модальное и тянется долго: время берём заново, иначе оставшаяся
                            // итерация цикла передаст локомоции и паузеру время до открытия меню.
                            now = clock.Elapsed;
                        }
                    }
                }

                // В тишине окна скрыты и кадров нет (ТЗ §37: 0 fps).
                var hidden = quiet.IsQuiet || measurement is { Hidden: true };
                if (cursorKnown && measurement is null)
                {
                    var seen = locomotion.Body;
                    var scale = world.MonitorAt(seen.X, seen.Y - 1)?.Scale ?? 1.0;
                    (double X, double Y)? middle = shown is not null && !hidden && !locomotion.IsHeld
                        ? (seen.X, seen.Y - (BodyMiddle * scale))
                        : null;
                    (double X, double Y)? cursor = !hidden && CursorPosition.Read() is { } point ? (point.X, point.Y) : null;
                    if (world.ObserveCursor(cursor, middle, now))
                    {
                        simulation.Submit(new CursorApproached());
                    }
                }

                try
                {
                    driver.Pump();
                }
                catch (Exception error) when (FaultBoundary.Recoverable(error))
                {
                    throw new SimulationFailedException(error);
                }

                // Сохранение по расписанию и забывание подтверждённого базой журнала (#33, #50).
                session.Tick();
                var state = simulation.Pigeon;
                if (visits.Update(locomotion, world, now, controls.NotificationsEnabled && measurement is null,
                    quiet.IsQuiet, state.Personality.Playfulness, state.Intent) is { } loss)
                {
                    simulation.Submit(new FootingLost(loss.Reason));
                }

                var body = locomotion.Body;
                var intent = state.Intent;
                if (measurement is { Resting: true })
                {
                    // Замер покоя: голубь стоит и дышит — клип idle, локомоция не идёт.
                    body = body.Gait == Gait.Hidden ? body : body with { Gait = Gait.Stand };
                    intent = Pigeon.Core.IntentKind.Groom;
                    locomotion.Update(now);
                }
                else if (!quiet.IsQuiet)
                {
                    // В тишине локомоция уже остановлена на входе и плана не меняет (#92, ревью).
                    locomotion.Execute(state.Intent, state.IntentTarget, state.IntentStartedTick);
                    Report(locomotion.Update(now), simulation);
                    body = locomotion.Body;
                }

                var moving = measurement is { Moving: true };
                var frame = hidden ? null : stage.Compose(world, body, intent, now);
                if (now < petted.Until && body.Gait == Gait.Stand && frame is { } content)
                {
                    // Поглаженный голубь сидит довольный, пока не кончится пауза.
                    frame = content with { Clip = "sit", ClipStarted = petted.Since };
                }

                if (moving && frame is { } walking)
                {
                    // Замер движения: шаг на месте со скоростью ходьбы, кадры по пройденному пути.
                    measuredWalk += (now - lastLoop).TotalSeconds * settings.WalkSpeed / settings.SizeOnScreen;
                    frame = walking with { Clip = "walk", Walked = measuredWalk };
                }

                lastLoop = now;
                var animating = moving || (measurement is not { Resting: true } && locomotion.IsMoving) || stage.IsAnimating(now);

                if (frame is not { } current)
                {
                    pigeon.Hide();
                    shadow.Hide();
                    shown = null;
                }
                else
                {
                    var sheet = sprites.Get(current.Clip, SpriteLibrary.BucketFor(current.Scale), now);
                    int index;
                    if (current.Clip == "walk")
                    {
                        index = ClipPlayer.FrameByDistance(sheet, current.Walked);
                    }
                    else
                    {
                        player.Play(current.Clip, current.ClipStarted);
                        index = player.FrameAt(sheet, now);
                    }

                    // В движении кадры идут по расписанию 60 Гц; на месте — только когда сменился
                    // кадр клипа или сцена. Переход из покоя в движение рисует сразу (#96).
                    var clipNext = !animating ? player.NextChange(sheet, now) : TimeSpan.Zero;
                    var due = schedule.Step((current, index), (shown, shownFrame), animating, clipNext, now);
                    if (due)
                    {
                        if (renderer.Draw(sheet, index, current, out var presentError))
                        {
                            presentFailures.OnSuccess();
                            shown = current;
                            shownFrame = index;
                            measurement?.OnFrame(now);
                            if (firstFrame)
                            {
                                firstFrame = false;
                                measurement?.OnFirstFrame();
                            }
                        }
                        else if (presentFailures.OnFailure(presentError))
                        {
                            pigeon.Hide();
                            shadow.Hide();
                            shown = null;
                            shownFrame = -1;
                        }
                    }
                }

                sprites.ReleaseUnused(now, UnusedClip);

                if (measurement is not null)
                {
                    measurement.Tick(now, () => new Dictionary<string, object>
                    {
                        ["level"] = world.Level.ToString(),
                        ["monitors"] = world.Topology.Monitors.Select(m => $"{m.Bounds.Width}×{m.Bounds.Height} @ {m.Scale:0.##}").ToArray(),
                        ["sprite_sheets_loaded"] = sprites.LoadedCount,
                        ["sprite_sheets_mb"] = Math.Round(sprites.LoadedBytes / 1048576.0, 1),
                        ["topmost_raises"] = keeper.Raises,
                    });
                    if (measurement.Finished)
                    {
                        break;
                    }
                }

                faults.Succeeded();

                // В движении кадры идут по композиции DWM: таймер ожидания слишком груб для 60 Гц. На
                // месте и без кадра — спать до смены кадра или опроса экрана. Отдельно ради тика
                // симуляции не просыпаемся: она досчитает пропущенные шаги при следующем пробуждении.
                var pace = FramePacing.Next(
                    hasFrame: frame is not null && !presentFailures.IsHidden,
                    animating,
                    schedule.NextChange,
                    nextRefresh: lastRefresh + WorldRefresh,
                    pollAt: now + (world.Cursor.IsNear ? CursorNearSleep
                        : controls.NotificationsEnabled && !quiet.IsQuiet ? TimeSpan.FromMilliseconds(200) : LongestSleep),
                    now);
                if (pace.AwaitComposition)
                {
                    MessageLoop.WaitForComposition();
                    continue;
                }

                MessageLoop.Wait(pace.Wake - clock.Elapsed);
            }
#pragma warning disable CA1031 // Граница восстановления: ошибка кадра — в журнал, голубь живёт дальше.
            catch (Exception error) when (FaultBoundary.Recoverable(error))
#pragma warning restore CA1031
            {
                if (!faults.Failed(error))
                {
                    return 3;
                }

                MessageLoop.Wait(faults.Pause);
            }
        }

        return 0;
    }

    /// <summary>Смена тишины — в симуляцию и одной строкой в журнал хоста (#31).</summary>
    private static void Announce(QuietMode quiet, PigeonSimulation simulation, HostLog log)
    {
        simulation.Submit(new QuietChanged(quiet.IsQuiet));
        log.Info(quiet.Reason switch
        {
            QuietReason.Manual => "Тишина по просьбе: голубь затих и спрятался.",
            QuietReason.Fullscreen => "Тишина: приложение во весь экран, голубь затих и спрятался.",
            _ => "Тишина кончилась: голубь просыпается.",
        });
    }

    /// <summary>Событие мыши над голубем — в жесты (ТЗ §11.8).</summary>
    private static IReadOnlyList<Gesture> Recognize(PointerGestures gestures, PointerEventArgs input, TimeSpan now) => input.Action switch
    {
        PointerAction.Hover or PointerAction.Drag => gestures.Move(input.X, input.Y, now),
        PointerAction.LeftDown => gestures.Press(input.X, input.Y, now),
        PointerAction.LeftUp => gestures.Release(input.X, input.Y, now),
        PointerAction.CaptureLost => gestures.Cancel(input.X, input.Y),
        _ => [],
    };

    /// <summary>
    /// Жест — в мир и в симуляцию: мир сразу показывает реакцию тела, симуляция записывает
    /// взаимодействие в журнал и меняет потребности и настроение (ТЗ §11.8).
    /// </summary>
    private static void Interact(
        Gesture gesture,
        DesktopLocomotion locomotion,
        PigeonSimulation simulation,
        TimeSpan now,
        ref (TimeSpan Since, TimeSpan Until) petted)
    {
        switch (gesture.Kind)
        {
            case GestureKind.Poke when !locomotion.IsHeld:
                locomotion.Flinch();
                simulation.Submit(new UserPoked());
                break;
            case GestureKind.Pet when !locomotion.IsHeld:
                locomotion.Settle(PettedFor);
                petted = (now < petted.Until ? petted.Since : now, now + PettedFor);
                simulation.Submit(new UserPetted());
                break;
            case GestureKind.PickUp:
                locomotion.PickUp(gesture.X, gesture.Y, now);
                if (locomotion.IsHeld)
                {
                    simulation.Submit(new UserPickedUp());
                }

                break;
            case GestureKind.Carry:
                locomotion.Carry(gesture.X, gesture.Y);
                break;
            case GestureKind.Drop when locomotion.IsHeld:
                locomotion.Drop(now);
                simulation.Submit(new UserDropped());
                break;
        }
    }

    /// <summary>События локомоции — в симуляцию: результат исполнения и потеря опоры.</summary>
    private static void Report(IReadOnlyList<LocomotionEvent> events, PigeonSimulation simulation)
    {
        foreach (var e in events)
        {
            switch (e)
            {
                case ActionReported report:
                    simulation.Submit(new ActionFinished(report.Intent, report.IntentStartedTick, report.Outcome, report.Failure));
                    break;
                case FootingGone gone:
                    simulation.Submit(new FootingLost(gone.Reason));
                    break;
            }
        }
    }
}
