#!/usr/bin/env bash
# Прогон pigeon-probe в headless-окружениях Linux (MVP-0, S0.3): X11 (Xvfb без оконного
# менеджера, с openbox, с openbox и композитором picom) и Wayland-композиторы в headless-режиме
# (Sway/wlroots, Weston, Mutter/GNOME, KWin/KDE). Проверка на уровне API и протоколов, без
# физического экрана.
#
# Запуск в контейнере, ничего не ставит на хост:
#   dotnet publish tools/Pigeon.Probe -c Release -r linux-x64 --self-contained \
#     -p:PublishSingleFile=true -p:InvariantGlobalization=true -o artifacts/probe/linux-x64
#   docker run --rm -v "$PWD/artifacts/probe/linux-x64:/probe:ro" \
#     -v "$PWD/tools/probe-linux:/scripts:ro" -v "$PWD/artifacts/probe/out:/out" \
#     ubuntu:24.04 bash /scripts/run-headless.sh
#
# Результат — по одному JSON на окружение в /out. В JSON нет имени машины и пользователя.
# Прогон возвращается nonzero, если хотя бы одно окружение не отдало валидный JSON или не поднялся
# композитор (#66): пустой или битый отчёт и пропуск окружения иначе выглядят как состоявшаяся
# проверка в матрице возможностей.
set -uo pipefail

PROBE="${PROBE:-/tmp/pigeon-probe}"
OUT="${OUT:-/out}"
PROBE_TIMEOUT="${PROBE_TIMEOUT:-60s}"
PROBE_KILL_AFTER="${PROBE_KILL_AFTER:-5s}"
WAIT_ATTEMPTS="${WAIT_ATTEMPTS:-50}"
WAIT_INTERVAL="${WAIT_INTERVAL:-0.2}"

failed=()  # проба не отдала валидный JSON или не прошла проверка сохранения
missing=() # окружение не поднялось: пробу в нём не проводили

# Проверяет, что файл — ровно один корневой JSON-объект с допустимым level, ожидаемым
# environment.session и (для wm/compositor) непустым environment.compositor и доступным C1.
# Возвращает: 0 — валидно (уровень в stdout), 1 — невалидно, 2 — нет JSON-парсера.
validate_probe_report() {
  local file=$1
  local expected_session=$2
  local expected_role=${3:-any}

  if command -v jq > /dev/null 2>&1; then
    if jq -ers --arg expected_session "$expected_session" --arg expected_role "$expected_role" '
      if (length == 1)
         and (.[0] | type == "object")
         and (.[0].level | type == "string")
         and (.[0].level == "L0" or .[0].level == "L1" or .[0].level == "L2" or .[0].level == "L3")
         and (.[0].environment | type == "object")
         and (.[0].environment.session == $expected_session)
         and (if $expected_role == "any" then true
              elif $expected_role == "wm" then
                (.[0].environment.compositor | type == "string") and (.[0].environment.compositor | length > 0)
              elif $expected_role == "compositor" then
                (.[0].environment.compositor | type == "string") and (.[0].environment.compositor | length > 0)
                and (.[0].checks | type == "array")
                and any(.[0].checks[]; (type == "object") and (.id == "C1") and (.status == "available"))
              else false end)
      then .[0].level
      else empty
      end
    ' < "$file" 2> /dev/null; then
      return 0
    fi
    return 1
  fi

  local py
  for py in python3 python; do
    if command -v "$py" > /dev/null 2>&1 && "$py" -c 'import json, sys; sys.exit(0 if sys.version_info[0] >= 3 else 1)' > /dev/null 2>&1; then
      EXPECTED_SESSION="$expected_session" EXPECTED_ROLE="$expected_role" "$py" -c '
import json, os, sys

def reject_constant(_):
    raise ValueError("invalid JSON constant")

try:
    raw = sys.stdin.buffer.read().decode("utf-8")
    data = json.loads(raw, parse_constant=reject_constant)
except Exception:
    sys.exit(1)

if not isinstance(data, dict):
    sys.exit(1)
level = data.get("level")
if not isinstance(level, str) or level not in ("L0", "L1", "L2", "L3"):
    sys.exit(1)
env = data.get("environment")
if not isinstance(env, dict) or env.get("session") != os.environ["EXPECTED_SESSION"]:
    sys.exit(1)
role = os.environ["EXPECTED_ROLE"]
if role == "any":
    pass
elif role == "wm":
    comp = env.get("compositor")
    if not isinstance(comp, str) or not comp:
        sys.exit(1)
elif role == "compositor":
    comp = env.get("compositor")
    checks = data.get("checks")
    if not isinstance(comp, str) or not comp or not isinstance(checks, list):
        sys.exit(1)
    if not any(isinstance(c, dict) and c.get("id") == "C1" and c.get("status") == "available" for c in checks):
        sys.exit(1)
else:
    sys.exit(1)
sys.stdout.buffer.write(level.encode("ascii"))
' < "$file" 2> /dev/null
      return $?
    fi
  done

  if command -v node > /dev/null 2>&1 && node -e 'process.exit(0)' > /dev/null 2>&1; then
    EXPECTED_SESSION="$expected_session" EXPECTED_ROLE="$expected_role" node -e '
const fs = require("fs");
let data;
try {
  data = JSON.parse(fs.readFileSync(0, "utf8"));
} catch {
  process.exit(1);
}
if (!data || typeof data !== "object" || Array.isArray(data)) {
  process.exit(1);
}
if (typeof data.level !== "string" || !["L0", "L1", "L2", "L3"].includes(data.level)) {
  process.exit(1);
}
if (!data.environment || typeof data.environment !== "object" || Array.isArray(data.environment)
    || data.environment.session !== process.env.EXPECTED_SESSION) {
  process.exit(1);
}
const role = process.env.EXPECTED_ROLE;
if (role === "any") {
  // ok
} else if (role === "wm") {
  if (typeof data.environment.compositor !== "string" || data.environment.compositor.length === 0) {
    process.exit(1);
  }
} else if (role === "compositor") {
  if (typeof data.environment.compositor !== "string" || data.environment.compositor.length === 0
      || !Array.isArray(data.checks)
      || !data.checks.some(c => c && typeof c === "object" && c.id === "C1" && c.status === "available")) {
    process.exit(1);
  }
} else {
  process.exit(1);
}
process.stdout.write(data.level);
' < "$file" 2> /dev/null
    return $?
  fi

  return 2
}

mark_missing() {
  local name=$1
  local reason=$2
  rm -f "$OUT/${name}.json" "$OUT/${name}.json.partial"
  echo "${name}: ${reason}"
  missing+=("$name")
}

run() {
  local name=$1
  local expected_session=$2
  local expected_role=${3:-any}
  shift 2
  if [ "$#" -gt 0 ]; then
    shift
  fi
  local code=0
  local report="$OUT/${name}.json"
  local err="$OUT/${name}.err"

  if ! rm -f "${report}.partial" "$report"; then
    echo "${name}: не удалось удалить предыдущий отчёт ${report}" >&2
    failed+=("$name")
    return
  fi

  # Зависшую пробу, игнорирующую SIGTERM, добиваем через -k: ожидание не должно тянуться вечно.
  # Отчёт сначала в .partial и попадает в /out только после строгой проверки JSON и сессии.
  timeout -k "$PROBE_KILL_AFTER" "$PROBE_TIMEOUT" "$PROBE" --json ${1+"$@"} > "${report}.partial" 2> "$err" || code=$?

  local level=""
  local val_code=0
  if [ "$code" -eq 0 ]; then
    level=$(validate_probe_report "${report}.partial" "$expected_session" "$expected_role") || val_code=$?
    level=$(printf '%s' "$level" | LC_ALL=C tr -d '\r\n')
  fi

  if [ "$code" -ne 0 ]; then
    echo "${name}: проба завершилась с кодом ${code}, см. ${name}.err"
    rm -f "${report}.partial" "$report"
    failed+=("$name")
    return
  fi
  if [ "$val_code" -eq 2 ]; then
    echo "${name}: не найден JSON-парсер (jq, python3, python или node)" >&2
    rm -f "${report}.partial" "$report"
    failed+=("$name")
    return
  fi
  if [ "$val_code" -ne 0 ] || [ -z "$level" ]; then
    # Пустой, битый, множественный или не соответствующий окружению отчёт не оставляем в /out.
    echo "${name}: невалидный отчёт (ожидалась сессия ${expected_session}, роль ${expected_role}), см. ${name}.err"
    rm -f "${report}.partial" "$report"
    failed+=("$name")
    return
  fi
  if ! mv "${report}.partial" "$report"; then
    echo "${name}: не удалось сохранить отчёт в ${report}" >&2
    rm -f "${report}.partial" "$report"
    failed+=("$name")
    return
  fi
  echo "${name}: ${level}"
}

wait_socket() {
  local socket=$1
  local pid=${2:-}
  local _
  for _ in $(seq 1 "$WAIT_ATTEMPTS"); do
    if [ -n "$pid" ] && ! kill -0 "$pid" 2> /dev/null; then
      return 1
    fi
    [ -S "$XDG_RUNTIME_DIR/$socket" ] && return 0
    sleep "$WAIT_INTERVAL"
  done
  return 1
}

wait_x11() {
  local display=$1
  local pid=${2:-}
  local _
  for _ in $(seq 1 "$WAIT_ATTEMPTS"); do
    if [ -n "$pid" ] && ! kill -0 "$pid" 2> /dev/null; then
      return 1
    fi
    if xdpyinfo -display "$display" > /dev/null 2>&1; then
      return 0
    fi
    sleep "$WAIT_INTERVAL"
  done
  return 1
}

wait_x11_wm() {
  local display=$1
  local pid=${2:-}
  local _ wm_id wm_name
  for _ in $(seq 1 "$WAIT_ATTEMPTS"); do
    if [ -n "$pid" ] && ! kill -0 "$pid" 2> /dev/null; then
      return 1
    fi
    wm_id=$(xprop -display "$display" -root _NET_SUPPORTING_WM_CHECK 2> /dev/null \
      | sed -n 's/.*window id # \(0x[0-9a-fA-F][0-9a-fA-F]*\).*/\1/p' \
      | head -n 1)
    wm_name=$(xprop -display "$display" -id "$wm_id" _NET_WM_NAME 2> /dev/null || true)
    if [ -n "$wm_id" ] && [ "$wm_id" != "0x0" ] \
       && grep -Eq '=[[:space:]]*".+"' <<< "$wm_name"; then
      return 0
    fi
    sleep "$WAIT_INTERVAL"
  done
  return 1
}

has_x11_compositor() {
  local display=$1
  local tmp_check="$OUT/.compositor-check.$$.json"
  local code=0
  rm -f "$tmp_check"
  DISPLAY="$display" timeout -k "$PROBE_KILL_AFTER" "$PROBE_TIMEOUT" "$PROBE" --json > "$tmp_check" 2> /dev/null || code=$?
  if [ "$code" -eq 0 ] && validate_probe_report "$tmp_check" x11 compositor > /dev/null 2>&1; then
    rm -f "$tmp_check"
    return 0
  fi
  rm -f "$tmp_check"
  return 1
}

wait_x11_compositor() {
  local display=$1
  local pid=${2:-}
  local _
  for _ in $(seq 1 "$WAIT_ATTEMPTS"); do
    if [ -n "$pid" ] && ! kill -0 "$pid" 2> /dev/null; then
      return 1
    fi
    if has_x11_compositor "$display"; then
      return 0
    fi
    sleep "$WAIT_INTERVAL"
  done
  return 1
}

stop_all() {
  pkill -f "Xvfb|openbox|picom|sway|weston|mutter|kwin_wayland" 2> /dev/null || true
  sleep 1
}

run_x11_suite() {
  unset WAYLAND_DISPLAY
  local xvfb_pid openbox_pid picom_pid

  Xvfb :1 -screen 0 1920x1080x24 > "$OUT/xvfb.log" 2>&1 &
  xvfb_pid=$!
  if wait_x11 :1 "$xvfb_pid"; then
    DISPLAY=:1 run x11-xvfb-no-wm x11 any

    DISPLAY=:1 openbox > "$OUT/openbox.log" 2>&1 &
    openbox_pid=$!
    if wait_x11_wm :1 "$openbox_pid"; then
      DISPLAY=:1 run x11-openbox x11 wm

      DISPLAY=:1 picom --backend xrender > "$OUT/picom.log" 2>&1 &
      picom_pid=$!
      if wait_x11_compositor :1 "$picom_pid"; then
        DISPLAY=:1 run x11-openbox-picom x11 compositor
      else
        mark_missing x11-openbox-picom "композитор picom не запустился или не занял _NET_WM_CM_S0, см. picom.log"
      fi
    else
      mark_missing x11-openbox "оконный менеджер openbox не запустился, см. openbox.log"
      mark_missing x11-openbox-picom "оконный менеджер openbox не запустился, см. openbox.log"
    fi
  else
    mark_missing x11-xvfb-no-wm "X-сервер Xvfb не запустился, см. xvfb.log"
    mark_missing x11-openbox "X-сервер Xvfb не запустился, см. xvfb.log"
    mark_missing x11-openbox-picom "X-сервер Xvfb не запустился, см. xvfb.log"
  fi
  stop_all
  unset DISPLAY
}

run_wayland_suite() {
  local pid

  # --- Wayland: wlroots ---
  WLR_BACKENDS=headless WLR_LIBINPUT_NO_DEVICES=1 WAYLAND_DISPLAY='' sway -c /dev/null > "$OUT/sway.log" 2>&1 &
  pid=$!
  if wait_socket wayland-1 "$pid"; then
    WAYLAND_DISPLAY=wayland-1 XDG_CURRENT_DESKTOP=sway run wayland-sway wayland any
  else
    mark_missing wayland-sway "композитор не запустился, см. sway.log"
  fi
  stop_all

  # --- Wayland: Weston ---
  weston --backend=headless --socket=wayland-weston > "$OUT/weston.log" 2>&1 &
  pid=$!
  if wait_socket wayland-weston "$pid"; then
    WAYLAND_DISPLAY=wayland-weston XDG_CURRENT_DESKTOP=weston run wayland-weston wayland any
  else
    mark_missing wayland-weston "композитор не запустился, см. weston.log"
  fi
  stop_all

  # --- Wayland: Mutter (GNOME) ---
  dbus-run-session -- mutter --headless --wayland --no-x11 --wayland-display=wayland-mutter \
    --virtual-monitor 1920x1080 > "$OUT/mutter.log" 2>&1 &
  pid=$!
  if wait_socket wayland-mutter "$pid"; then
    WAYLAND_DISPLAY=wayland-mutter XDG_CURRENT_DESKTOP=GNOME run wayland-mutter wayland any
  else
    mark_missing wayland-mutter "композитор не запустился, см. mutter.log"
  fi
  stop_all

  # --- Wayland: KWin (KDE) ---
  dbus-run-session -- kwin_wayland --virtual --socket wayland-kwin --width 1920 --height 1080 \
    > "$OUT/kwin.log" 2>&1 &
  pid=$!
  if wait_socket wayland-kwin "$pid"; then
    WAYLAND_DISPLAY=wayland-kwin XDG_CURRENT_DESKTOP=KDE run wayland-kwin wayland any
  else
    mark_missing wayland-kwin "композитор не запустился, см. kwin.log"
  fi
  stop_all
}

main() {
  export DEBIAN_FRONTEND=noninteractive
  # Тома с Windows-хоста приходят без бита исполнения. Без пробы запускать нечего — выходим сразу,
  # иначе все окружения ошибочно запишутся в «неотдавшие JSON», а не в сорванный прогон.
  if ! cp /probe/pigeon-probe "$PROBE" || ! chmod +x "$PROBE"; then
    echo "Не удалось подготовить ${PROBE} из /probe — пробировать нечем" >&2
    exit 1
  fi
  mkdir -p "$OUT"
  export XDG_RUNTIME_DIR=/tmp/xdg
  mkdir -p "$XDG_RUNTIME_DIR"
  chmod 700 "$XDG_RUNTIME_DIR"

  echo "Установка окружений..."
  # Провал apt-get не глотаем: без пакетов окружения не поднимутся, и молчаливое «часть не
  # установилась» иначе тонет в тех же «окружения не поднялись» в конце. stderr остаётся видимым.
  if ! apt-get update -qq; then
    echo "apt-get update не удался — окружения не установятся" >&2
    exit 1
  fi
  if ! apt-get install -y -qq --no-install-recommends \
    xvfb openbox picom x11-utils libxss1 libxrandr2 libxext6 \
    libwayland-client0 sway weston mutter kwin-wayland dbus dbus-x11 \
    libcap2-bin ca-certificates jq > /dev/null; then
    echo "apt-get install не удался — прогон без окружений не состоится" >&2
    exit 1
  fi
  if ! command -v jq > /dev/null 2>&1; then
    echo "jq не найден после установки пакетов — проверка отчётов невозможна" >&2
    exit 1
  fi

  # У kwin_wayland есть file capabilities (cap_sys_nice); в непривилегированном контейнере
  # такой бинарник не запускается, поэтому снимаем их в копии внутри контейнера.
  setcap -r "$(command -v kwin_wayland)" 2> /dev/null || true

  run_x11_suite
  run_wayland_suite

  # Неподнявшееся окружение — не «так вышло», а несостоявшаяся проверка: код выхода nonzero,
  # чтобы такой прогон не приняли как результат для матрицы.
  if [ "${#missing[@]}" -gt 0 ] || [ "${#failed[@]}" -gt 0 ]; then
    if [ "${#missing[@]}" -gt 0 ]; then
      echo "Окружения не поднялись, проверка в них не проводилась: ${missing[*]}"
    fi
    if [ "${#failed[@]}" -gt 0 ]; then
      echo "Несостоявшиеся пробы: ${failed[*]} — см. ${OUT}/*.err"
    fi
    exit 1
  fi

  echo "Готово: ${OUT}"
}

if [ "${BASH_SOURCE[0]:-}" = "$0" ]; then
  main ${1+"$@"}
fi
