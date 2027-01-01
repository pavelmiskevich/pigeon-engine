"""S0.4. Управляемые окна Tk под X11. Чужие окна и их содержимое не читаются."""
import json
import math
from pathlib import Path
import sys
import time
import tkinter as tk


def edges(box, above, screen, width, height):
    """Свободная полоса для тела над верхней кромкой, интервалы полуоткрытые."""
    left, top, right, bottom = box
    if top < height or top >= screen[1] or bottom <= top:
        return []
    spans = [(max(0, left), min(screen[0], right))]
    for x, y, end, floor in above:
        if floor <= top - height or y > top or end <= x or floor <= y:
            continue
        free = []
        for start, stop in spans:
            if end <= start or x >= stop:
                free.append((start, stop))
            else:
                if x - start >= width:
                    free.append((start, x))
                if stop - end >= width:
                    free.append((end, stop))
        spans = free
        if not spans:
            break
    return [(a, b) for a, b in spans if b - a >= width]


def stats(values):
    ordered = sorted(values)
    return {f"p{p}": round(ordered[math.ceil(len(ordered) * p / 100) - 1], 4)
            for p in (50, 95, 99, 100)}


def benchmark():
    screen = (1280, 800)
    assert edges((0, 160, 400, 400), [(150, 40, 240, 180)], screen, 100, 90) == [(0, 150), (240, 400)]
    assert not edges((0, 30, 400, 400), [], screen, 100, 90)
    boxes = [(i * 73 % 920, 150 + i * 41 % 450, i * 73 % 920 + 320, 310 + i * 41 % 450)
             for i in range(50)]
    times = []
    for _ in range(200):
        start = time.perf_counter_ns()
        for i, box in enumerate(boxes):
            edges(box, boxes[:i], screen, 100, 90)
        times.append((time.perf_counter_ns() - start) / 1e6)
    return stats(times)


def frame(root, folder, clip):
    info = json.loads((folder / f"{clip}@1x.json").read_text(encoding="utf-8"))
    first = info["frames"][0]
    rect, source = first["frame"], first["spriteSourceSize"]
    atlas = tk.PhotoImage(master=root, file=str(folder / info["meta"]["image"]))
    image = tk.PhotoImage(master=root)
    x, y = rect["x"], rect["y"]
    root.tk.call(str(image), "copy", str(atlas), "-from", x, y, x + rect["w"], y + rect["h"])
    return image, info["meta"]["pigeon"]["anchor"]["y"] - source["y"]


def measure(folder):
    root = tk.Tk()
    root.withdraw()
    if root.tk.call("tk", "windowingsystem") != "x11":
        raise RuntimeError("Для замера нужен X11")
    screen = root.winfo_screenwidth(), root.winfo_screenheight()
    idle, feet = frame(root, folder, "idle")
    fly, _ = frame(root, folder, "fly")
    width = idle.width()

    def window(x, y, w, h, color):
        item = tk.Toplevel(root, background=color)
        item.overrideredirect(True)
        item.geometry(f"{w}x{h}+{x}+{y}")
        return item

    target = window(110, 360, 580, 250, "#456187")
    bird = window(0, 0, width, idle.height(), "#ecf3fa")
    label = tk.Label(bird, image=idle, borderwidth=0, highlightthickness=0, background="#ecf3fa")
    label.pack()
    cover = window(60, 150, 850, 240, "#906342")
    cover.withdraw()
    root.update()
    events = []

    def refresh(event):
        if event.widget in (target, cover):
            events.append(event.type)

    for item in (target, cover):
        for name in ("Configure", "Map", "Unmap", "Destroy", "Visibility"):
            item.bind(f"<{name}>", refresh)

    def settle(start):
        until = time.perf_counter() + 2
        while not events:
            root.update()
            if time.perf_counter() > until:
                raise TimeoutError("Нет события окна")
        root.update()
        events.clear()
        stack = list(reversed(root.tk.splitlist(root.tk.call("wm", "stackorder", root._w))))
        span = []
        if str(target) in stack:
            x, y = target.winfo_rootx(), target.winfo_rooty()
            above = []
            if str(cover) in stack[:stack.index(str(target))]:
                cx, cy = cover.winfo_rootx(), cover.winfo_rooty()
                above.append((cx, cy, cx + cover.winfo_width(), cy + cover.winfo_height()))
            span = edges((x, y, x + target.winfo_width(), y + target.winfo_height()), above, screen, width, feet)
        if span:
            left, right = max(span, key=lambda pair: pair[1] - pair[0])
            bx, by = (left + right - width) // 2, y - feet
            label.configure(image=idle)
        else:
            bx, by = bird.winfo_rootx(), max(0, bird.winfo_rooty() - 36)
            label.configure(image=fly)
        # Поднятие окна меняет его конфигурацию. Оно должно завершиться до установки координат.
        bird.lift()
        root.update()
        bird.geometry(f"{width}x{idle.height()}+{bx}+{by}")
        root.update_idletasks()
        # Обработка очереди Tk может завершиться раньше, чем X-сервер подтвердит
        # перемещение окна. В задержку включаем доставку нового положения обратно.
        root.update()
        while (bird.winfo_rootx(), bird.winfo_rooty()) != (bx, by):
            bird.geometry(f"{width}x{idle.height()}+{bx}+{by}")
            if time.perf_counter() > until:
                raise TimeoutError(f"Окно осталось в {bird.winfo_rootx(), bird.winfo_rooty()}, ожидалось {bx, by}")
            root.update()
        elapsed = (time.perf_counter_ns() - start) / 1e6
        events.clear()
        if not span:
            for step in range(1, 9):
                bird.geometry(f"+{bx + 6 * step}+{max(0, by - 9 * step)}")
                root.update()
                time.sleep(0.012)
        return bool(span), elapsed

    def change(action, expected):
        root.update()
        events.clear()
        start = time.perf_counter_ns()
        action()
        perched, elapsed = settle(start)
        if perched != expected:
            raise AssertionError("Неверная реакция на изменение опоры")
        return elapsed

    times = []
    for i in range(200):
        times.append(change(lambda: target.geometry(f"+{120 + i}+360"), True))
        assert bird.winfo_rooty() + feet == target.winfo_rooty()
        assert target.winfo_rootx() == 120 + i
    result = {"moves": len(times), "follow_ms": stats(times)}
    result["cover_ms"] = change(lambda: (cover.deiconify(), cover.lift()), False)
    change(cover.withdraw, True)
    result["unmap_ms"] = change(target.withdraw, False)
    change(target.deiconify, True)
    result["destroy_ms"] = change(target.destroy, False)
    root.destroy()
    return result


if __name__ == "__main__":
    result = {"edges_50_ms": benchmark()}
    if len(sys.argv) == 2:
        result.update(measure(Path(sys.argv[1])))
    print("PERCH_RESULT", json.dumps(result))
