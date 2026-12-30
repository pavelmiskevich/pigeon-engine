#!/usr/bin/env bash
# Проверки скриптов пробы (#66): формат под bash 3.2 с macOS, синтаксис и поведенческие тесты
# tools/ci/capability-probe.sh, tools/probe-linux/run-headless.sh и общего валидатора
# tools/probe-linux/validate-probe-json.sh.
#
#   tools/ci/test-capability-probe.sh
#
# Формат: /bin/bash 3.2 на macOS в UTF-8 locale включает байт 0xC2 следующего за именем символа
# (например закрывающей «»») в имя переменной, и «$name» падает с unbound variable. Поэтому после
# $имя внутри строк не должно стоять небайт ASCII — только ${имя}. Проверка ниже сторожит это во
# всех скриптах пробы; в комментариях тоже держим braced-форму, чтобы правило было без исключений.
set -u

here=$(cd "$(dirname "$0")" && pwd)
probe_script="${here}/capability-probe.sh"
headless_script="${here}/../probe-linux/run-headless.sh"
validator_script="${here}/../probe-linux/validate-probe-json.sh"
scripts="${probe_script} ${headless_script} ${validator_script} ${here}/test-capability-probe.sh"
failures=0

fail() {
  echo "FAIL: $1"
  failures=$((failures + 1))
}

pass() {
  echo "ok:   $1"
}

bash_bin=$(command -v bash)
rm_bin=$(command -v rm)
mv_bin=$(command -v mv)
tr_bin=$(command -v tr)
cat_bin=$(command -v cat)
sleep_bin=$(command -v sleep)
wc_bin=$(command -v wc)

wrap_bin() {
  local dest_dir=$1
  local name=$2
  local real_path=$3
  cat > "${dest_dir}/${name}" <<EOF
#!${bash_bin}
exec "${real_path}" \${1+"\$@"}
EOF
  chmod +x "${dest_dir}/${name}"
}

count_lines() {
  "$wc_bin" -l < "$1" | "$tr_bin" -d '[:space:]'
}

# --- 1. Синтаксис и формат для bash 3.2 ---
for script in ${scripts}; do
  if bash -n "$script"; then
    pass "${script}: синтаксис bash корректен"
  else
    fail "${script}: ошибка синтаксиса bash"
  fi
done

check_format() {
  local file=$1 hits
  hits=$(LC_ALL=C tr -d '\r' < "$file" | LC_ALL=C grep -nE '^[^#]*\$[A-Za-z_][A-Za-z0-9_]*[^ -~]') || hits=""
  if [ -n "$hits" ]; then
    fail "${file}: \$имя без { } сразу перед не-ASCII (bash 3.2 на macOS сломается):"
    echo "$hits"
  else
    pass "${file}: после \$имя только braced-форма или ASCII"
  fi
}

for script in ${scripts}; do
  check_format "$script"
done

work=$(mktemp -d) || exit 1
trap 'rm -rf "$work"' EXIT

# --- Фикстуры отчётов ---
cat > "${work}/valid.json" <<'EOF'
{
  "environment": { "os": "macos", "session": "aqua", "проверка": "кириллица в конце файла" },
  "level": "L2",
  "monitors": []
}
EOF
: > "${work}/empty.txt"
printf '{\n  "environment": { "os": "linux" },\n  "level": "L2",\n  "monitors": [\n' > "${work}/truncated.json"
printf 'Уровень: L2 (DesktopEnhanced)\nМониторы (1):\n' > "${work}/text.txt"
printf '{ "level": "L9", "monitors": [] }\n' > "${work}/badlevel.json"
printf '{"level":"L2","monitors":[}\n' > "${work}/broken.json"
printf '{"level":"L1"}{"level":"L3"}\n' > "${work}/multi.json"
printf '["L2"]\n' > "${work}/array.json"
printf '{"environment":{"session":"x11"},"level":"L2","x":NaN}\n' > "${work}/nan.json"
printf '{"environment":{"session":"x11"},"level":"L2","x":Infinity}\n' > "${work}/inf.json"
printf '{"environment":{"session":"x11"},"level":"L2","x":-Infinity}\n' > "${work}/neginf.json"
printf '{"environment":{"session":"x11"},"level":"L2","x":0123}\n' > "${work}/leading-zero.json"

cat > "${work}/x11-none.json" <<'EOF'
{ "environment": { "os": "Linux", "session": "none", "compositor": null }, "level": "L1", "monitors": [], "checks": [] }
EOF
cat > "${work}/x11-nowm.json" <<'EOF'
{ "environment": { "os": "Linux", "session": "x11", "compositor": null }, "level": "L1", "monitors": [], "checks": [{ "id": "C1", "status": "unavailable" }] }
EOF
cat > "${work}/x11-wm.json" <<'EOF'
{ "environment": { "os": "Linux", "session": "x11", "compositor": "Openbox" }, "level": "L1", "monitors": [], "checks": [{ "id": "C1", "status": "unavailable" }] }
EOF
cat > "${work}/x11-comp.json" <<'EOF'
{ "environment": { "os": "Linux", "session": "x11", "compositor": "Openbox" }, "level": "L3", "monitors": [], "checks": [{ "id": "C1", "status": "available" }] }
EOF
cat > "${work}/wayland-ok.json" <<'EOF'
{ "environment": { "os": "Linux", "session": "wayland", "compositor": "sway" }, "level": "L2", "monitors": [], "checks": [{ "id": "C1", "status": "available" }] }
EOF

# --- 2. Поведение capability-probe.sh ---
stub="${work}/bin"
mkdir -p "$stub"
cat > "${stub}/dotnet" <<EOF
#!${bash_bin}
"${cat_bin}" "\${STUB_FILE:?}"
exit "\${STUB_EXIT:-0}"
EOF
chmod +x "${stub}/dotnet"

summary="${work}/step-summary.md"

run_probe_keep() {
  local stub_file=$1
  local stub_exit=$2
  local path_val=$3
  : > "$summary"
  ( cd "$work" && env PATH="$path_val" STUB_FILE="$stub_file" STUB_EXIT="$stub_exit" \
      GITHUB_STEP_SUMMARY="$summary" "$bash_bin" "$probe_script" probe-smoke ) > "${work}/out.log" 2>&1
}

run_probe_fresh() {
  rm -f "${work}/probe-smoke.json" "${work}/probe-smoke.json.partial"
  run_probe_keep "$1" "$2" "$3"
}

default_path="${stub}:${PATH}"

# 2.1 Валидный JSON.
if run_probe_fresh "${work}/valid.json" 0 "$default_path" && [ -s "${work}/probe-smoke.json" ] && grep -q "уровень L2" "$summary"; then
  pass "ci: валидный JSON сохранён, саммари заполнено"
else
  fail "ci: ожидаем отчёт и «уровень L2» в саммари; вывод: $(cat "${work}/out.log")"
fi

# 2.2 Повторный запуск с кодом 7 БЕЗ предварительного удаления старого отчёта.
if run_probe_keep "${work}/valid.json" 7 "$default_path" && [ ! -e "${work}/probe-smoke.json" ] && grep -q "не сохранён" "$summary"; then
  pass "ci: код 7 удаляет предыдущий отчёт и не оставляет старый JSON"
else
  fail "ci: ожидаем удаления старого probe-smoke.json при коде 7; вывод: $(cat "${work}/out.log")"
fi

# 2.3 Повторный запуск с битым JSON БЕЗ предварительного удаления старого отчёта.
run_probe_fresh "${work}/valid.json" 0 "$default_path" > /dev/null 2>&1
if run_probe_keep "${work}/broken.json" 0 "$default_path" && [ ! -e "${work}/probe-smoke.json" ] && grep -q "не сохранён" "$summary"; then
  pass "ci: битый JSON после успешного запуска удаляет предыдущий отчёт"
else
  fail "ci: ожидаем удаления старого probe-smoke.json при битом JSON; вывод: $(cat "${work}/out.log")"
fi

# 2.4 Невалидные входные данные (включая нестандартные JSON-токены NaN, Infinity, -Infinity, 0123).
for case_spec in \
  "empty.txt:пустой отчёт" \
  "truncated.json:обрезанный JSON" \
  "text.txt:текстовый отчёт" \
  "badlevel.json:уровень L9" \
  "broken.json:повреждённый JSON" \
  "multi.json:два корневых объекта" \
  "array.json:массив вместо объекта" \
  "nan.json:NaN вне RFC 8259" \
  "inf.json:Infinity вне RFC 8259" \
  "neginf.json:-Infinity вне RFC 8259" \
  "leading-zero.json:0123 с ведущим нулём"; do
  file_name=${case_spec%%:*}
  label=${case_spec#*:}
  if run_probe_fresh "${work}/${file_name}" 0 "$default_path" && [ ! -e "${work}/probe-smoke.json" ]; then
    pass "ci: ${label} отклонён"
  else
    fail "ci: ${label} не должен сохраняться; вывод: $(cat "${work}/out.log")"
  fi
done

# 2.5 Если установлен node — проверяем строгий резервный парсер node без python3/python/jq.
if node_bin=$(command -v node 2> /dev/null) && "$node_bin" -e 'process.exit(0)' > /dev/null 2>&1; then
  nodeonly="${work}/bin-nodeonly"
  mkdir -p "$nodeonly"
  wrap_bin "$nodeonly" rm "$rm_bin"
  wrap_bin "$nodeonly" mv "$mv_bin"
  wrap_bin "$nodeonly" tr "$tr_bin"
  wrap_bin "$nodeonly" cat "$cat_bin"
  wrap_bin "$nodeonly" dotnet "${stub}/dotnet"
  wrap_bin "$nodeonly" node "$node_bin"
  for file_name in broken.json multi.json nan.json inf.json neginf.json leading-zero.json; do
    if run_probe_fresh "${work}/${file_name}" 0 "$nodeonly" && [ ! -e "${work}/probe-smoke.json" ]; then
      pass "ci (node): ${file_name} отклонён"
    else
      fail "ci (node): ${file_name} не должен сохраняться; вывод: $(cat "${work}/out.log")"
    fi
  done
  if run_probe_fresh "${work}/valid.json" 0 "$nodeonly" && [ -s "${work}/probe-smoke.json" ]; then
    pass "ci (node): valid.json принят"
  else
    fail "ci (node): valid.json должен сохраняться; вывод: $(cat "${work}/out.log")"
  fi
fi

# 2.6 Отсутствие строгого JSON-парсера (даже при наличии jq): скрипт обязан упасть.
noparser="${work}/bin-noparser"
mkdir -p "$noparser"
wrap_bin "$noparser" rm "$rm_bin"
wrap_bin "$noparser" mv "$mv_bin"
wrap_bin "$noparser" tr "$tr_bin"
wrap_bin "$noparser" cat "$cat_bin"
wrap_bin "$noparser" dotnet "${stub}/dotnet"

run_probe_fresh "${work}/valid.json" 0 "$noparser"
rc=$?
if [ "$rc" -ne 0 ] && [ ! -e "${work}/probe-smoke.json" ]; then
  pass "ci: без JSON-парсера проба завершается ошибкой и не публикует отчёт"
else
  fail "ci: ожидаем ненулевой код без парсера (rc=${rc}); вывод: $(cat "${work}/out.log")"
fi

if jq_bin=$(command -v jq 2> /dev/null); then
  jqonly="${work}/bin-jqonly"
  mkdir -p "$jqonly"
  wrap_bin "$jqonly" rm "$rm_bin"
  wrap_bin "$jqonly" mv "$mv_bin"
  wrap_bin "$jqonly" tr "$tr_bin"
  wrap_bin "$jqonly" cat "$cat_bin"
  wrap_bin "$jqonly" dotnet "${stub}/dotnet"
  wrap_bin "$jqonly" jq "$jq_bin"

  run_probe_fresh "${work}/valid.json" 0 "$jqonly"
  rc=$?
  if [ "$rc" -ne 0 ] && [ ! -e "${work}/probe-smoke.json" ]; then
    pass "ci: один только jq не считается строгим парсером"
  else
    fail "ci: ожидаем отказ при наличии только jq (rc=${rc}); вывод: $(cat "${work}/out.log")"
  fi
fi

# 2.7 Ошибка mv: ненулевой код, нет файла и нет сообщения об успехе.
mvfail="${work}/bin-mvfail"
mkdir -p "$mvfail"
cat > "${mvfail}/mv" <<EOF
#!${bash_bin}
exit 1
EOF
chmod +x "${mvfail}/mv"
run_probe_fresh "${work}/valid.json" 0 "${mvfail}:${default_path}"
rc=$?
if [ "$rc" -ne 0 ] && [ ! -e "${work}/probe-smoke.json" ] && [ ! -e "${work}/probe-smoke.json.partial" ] \
   && ! grep -q "полный отчёт" "$summary" && ! grep -q "уровень L2" "${work}/out.log"; then
  pass "ci: ошибка mv завершается ненулевым кодом без ложного успеха"
else
  fail "ci: ожидаем ошибку при сбое mv (rc=${rc}); вывод: $(cat "${work}/out.log"); саммари: $(cat "$summary")"
fi

# --- 3. Поведение run-headless.sh ---
# Готовим совместимый timeout ДО всех headless-тестов: на macOS без GNU coreutils timeout может
# отсутствовать, и без этой подготовки первые сценарии падают с кодом 127.
timeout_dir=""
has_gnu_timeout=0
if [ "${TEST_FORCE_NO_TIMEOUT:-0}" != "1" ] && command -v timeout > /dev/null 2>&1 && timeout -k 1s 1s true > /dev/null 2>&1; then
  has_gnu_timeout=1
  headless_path="$PATH"
elif [ "${TEST_FORCE_NO_TIMEOUT:-0}" != "1" ] && command -v gtimeout > /dev/null 2>&1 && gtimeout -k 1s 1s true > /dev/null 2>&1; then
  timeout_dir="${work}/bin-timeout"
  mkdir -p "$timeout_dir"
  wrap_bin "$timeout_dir" timeout "$(command -v gtimeout)"
  has_gnu_timeout=1
  headless_path="${timeout_dir}:${PATH}"
else
  timeout_dir="${work}/bin-timeout"
  mkdir -p "$timeout_dir"
  cat > "${timeout_dir}/timeout" <<EOF
#!${bash_bin}
if [ -n "\${STUB_TIMEOUT_LOG:-}" ]; then
  printf '%s\n' "\$*" >> "\$STUB_TIMEOUT_LOG"
fi
if [ -n "\${STUB_TIMEOUT_EXIT:-}" ]; then
  exit "\$STUB_TIMEOUT_EXIT"
fi
if [ "\${1:-}" = "-k" ]; then
  shift 2
fi
shift
exec "\$@"
EOF
  chmod +x "${timeout_dir}/timeout"
  has_gnu_timeout=0
  headless_path="${timeout_dir}:${PATH}"
fi

run_headless_check() {
  local case_dir
  case_dir=$(mktemp -d "${work}/hl-XXXXXX") || return 1
  local case_out="${case_dir}/out"
  mkdir -p "$case_out"
  local fake_probe="${case_dir}/fake-probe"
  cat > "$fake_probe" <<EOF
#!${bash_bin}
if [ -n "\${STUB_CALLS_LOG:-}" ]; then
  echo "called" >> "\$STUB_CALLS_LOG"
fi
if [ -n "\${STUB_TRAP_TERM:-}" ]; then
  trap '' TERM
fi
if [ -n "\${STUB_SLEEP:-}" ]; then
  "${sleep_bin}" "\${STUB_SLEEP}"
fi
"${cat_bin}" "\${STUB_FILE:?}"
exit "\${STUB_EXIT:-0}"
EOF
  chmod +x "$fake_probe"
  echo "$case_dir"
}

# 3.1 Валидный x11 и wayland.
cdir=$(run_headless_check)
if (
  PATH="$headless_path"
  # shellcheck disable=SC1090
  source "$headless_script"
  # shellcheck disable=SC2034
  PROBE="${cdir}/fake-probe"
  OUT="${cdir}/out"
  STUB_FILE="${work}/x11-comp.json" STUB_EXIT=0 run x11-openbox-picom x11 compositor
  STUB_FILE="${work}/wayland-ok.json" STUB_EXIT=0 run wayland-sway wayland any
  # shellcheck disable=SC2154
  [ "${#failed[@]}" -eq 0 ] && [ -s "${OUT}/x11-openbox-picom.json" ] && [ -s "${OUT}/wayland-sway.json" ]
) > "${cdir}/out.log" 2>&1; then
  pass "headless: валидные отчёты x11 (compositor) и wayland сохраняются"
else
  fail "headless: валидные отчёты отклонены: $(cat "${cdir}/out.log")"
fi

# 3.2 Невалидный JSON, нестандартные токены, множественные объекты, несовпадение сессии и роли.
for spec in \
  "broken.json:x11:any:битый JSON" \
  "multi.json:x11:any:два корневых объекта" \
  "nan.json:x11:any:NaN вне RFC 8259" \
  "inf.json:x11:any:Infinity вне RFC 8259" \
  "neginf.json:x11:any:-Infinity вне RFC 8259" \
  "leading-zero.json:x11:any:0123 с ведущим нулём" \
  "x11-none.json:x11:any:сессия none вместо x11" \
  "x11-nowm.json:wayland:any:сессия x11 вместо wayland" \
  "x11-nowm.json:x11:wm:отсутствие WM при роли wm" \
  "x11-wm.json:x11:compositor:недоступный C1 при роли compositor"; do
  IFS=':' read -r fname sess role label <<EOF
${spec}
EOF
  cdir=$(run_headless_check)
  if (
    PATH="$headless_path"
    # shellcheck disable=SC1090
    source "$headless_script"
    # shellcheck disable=SC2034
    PROBE="${cdir}/fake-probe"
    OUT="${cdir}/out"
    STUB_FILE="${work}/${fname}" STUB_EXIT=0 run case-env "$sess" "$role"
    # shellcheck disable=SC2154
    [ "${#failed[@]}" -eq 1 ] && [ ! -e "${OUT}/case-env.json" ] && [ ! -e "${OUT}/case-env.json.partial" ]
  ) > "${cdir}/out.log" 2>&1; then
    pass "headless: ${label} отклонён"
  else
    fail "headless: ${label} не должен приниматься: $(cat "${cdir}/out.log")"
  fi
done

# 3.3 Повторный запуск: падение удаляет старый отчёт.
cdir=$(run_headless_check)
if (
  PATH="$headless_path"
  # shellcheck disable=SC1090
  source "$headless_script"
  # shellcheck disable=SC2034
  PROBE="${cdir}/fake-probe"
  OUT="${cdir}/out"
  STUB_FILE="${work}/x11-wm.json" STUB_EXIT=0 run x11-openbox x11 wm
  [ -s "${OUT}/x11-openbox.json" ] || exit 1
  STUB_FILE="${work}/x11-wm.json" STUB_EXIT=7 run x11-openbox x11 wm
  # shellcheck disable=SC2154
  [ "${#failed[@]}" -eq 1 ] && [ ! -e "${OUT}/x11-openbox.json" ]
) > "${cdir}/out.log" 2>&1; then
  pass "headless: падение при повторном запуске удаляет предыдущий отчёт"
else
  fail "headless: старый отчёт не удалён при сбое: $(cat "${cdir}/out.log")"
fi

# 3.4 Ошибка mv в run-headless.sh.
cdir=$(run_headless_check)
hl_mvfail="${cdir}/bin-mvfail"
mkdir -p "$hl_mvfail"
cat > "${hl_mvfail}/mv" <<EOF
#!${bash_bin}
exit 1
EOF
chmod +x "${hl_mvfail}/mv"
if (
  # shellcheck disable=SC1090
  source "$headless_script"
  # shellcheck disable=SC2034
  PROBE="${cdir}/fake-probe"
  OUT="${cdir}/out"
  PATH="${hl_mvfail}:${headless_path}" STUB_FILE="${work}/x11-nowm.json" STUB_EXIT=0 run x11-xvfb-no-wm x11 any
  # shellcheck disable=SC2154
  [ "${#failed[@]}" -eq 1 ] && [ ! -e "${OUT}/x11-xvfb-no-wm.json" ] && [ ! -e "${OUT}/x11-xvfb-no-wm.json.partial" ]
) > "${cdir}/out.log" 2>&1; then
  pass "headless: ошибка mv засчитывается как провал и чистит файлы"
else
  fail "headless: ошибка mv не обработана: $(cat "${cdir}/out.log")"
fi

# 3.5 Регрессионный тест таймаута: зависшая проба, игнорирующая SIGTERM, добивается через -k.
cdir=$(run_headless_check)
if [ "$has_gnu_timeout" -eq 0 ]; then
  if (
    PATH="$headless_path"
    # shellcheck disable=SC1090
    source "$headless_script"
    # shellcheck disable=SC2034
    PROBE="${cdir}/fake-probe"
    # shellcheck disable=SC2034
    OUT="${cdir}/out"
    # shellcheck disable=SC2034
    PROBE_TIMEOUT=1s
    # shellcheck disable=SC2034
    PROBE_KILL_AFTER=1s
    STUB_TIMEOUT_LOG="${cdir}/timeout.args" STUB_TIMEOUT_EXIT=137 \
      STUB_FILE="${work}/x11-nowm.json" STUB_EXIT=0 run hung-probe x11 any
    # shellcheck disable=SC2154
    [ "${#failed[@]}" -eq 1 ] && grep -q -- "-k 1s 1s" "${cdir}/timeout.args"
  ) > "${cdir}/out.log" 2>&1; then
    pass "headless: timeout получает флаг -k (проверено заглушкой, нет GNU timeout)"
  else
    fail "headless: timeout не получил -k: $(cat "${cdir}/out.log")"
  fi
else
  if (
    PATH="$headless_path"
    # shellcheck disable=SC1090
    source "$headless_script"
    # shellcheck disable=SC2034
    PROBE="${cdir}/fake-probe"
    # shellcheck disable=SC2034
    OUT="${cdir}/out"
    # shellcheck disable=SC2034
    PROBE_TIMEOUT=1s
    # shellcheck disable=SC2034
    PROBE_KILL_AFTER=1s
    start_sec=$SECONDS
    STUB_TRAP_TERM=1 STUB_SLEEP=15 STUB_FILE="${work}/x11-nowm.json" STUB_EXIT=0 run hung-probe x11 any
    elapsed=$((SECONDS - start_sec))
    echo "elapsed=${elapsed}"
    # shellcheck disable=SC2154
    [ "$elapsed" -lt 10 ] && [ "${#failed[@]}" -eq 1 ] && [ ! -e "${OUT}/hung-probe.json" ]
  ) > "${cdir}/out.log" 2>&1; then
    pass "headless: timeout -k добивает процесс, игнорирующий SIGTERM"
  else
    fail "headless: timeout -k не добил зависшую пробу: $(cat "${cdir}/out.log")"
  fi
fi

# 3.6 Готовность X11, openbox и picom (run_x11_suite).
run_x11_case() {
  local mode=$1
  local case_dir
  case_dir=$(mktemp -d "${work}/x11-XXXXXX") || return 1
  local case_bin="${case_dir}/bin"
  local case_out="${case_dir}/out"
  mkdir -p "$case_bin" "$case_out"

  cat > "${case_bin}/Xvfb" <<EOF
#!${bash_bin}
echo "\$\$" >> "${case_dir}/pids"
if [ "${mode}" = "no-x11" ]; then
  exit 1
fi
"${sleep_bin}" 30
EOF
  cat > "${case_bin}/openbox" <<EOF
#!${bash_bin}
echo "\$\$" >> "${case_dir}/pids"
if [ "${mode}" = "no-wm" ]; then
  exit 1
fi
"${sleep_bin}" 30
EOF
  cat > "${case_bin}/picom" <<EOF
#!${bash_bin}
echo "\$\$" >> "${case_dir}/pids"
if [ "${mode}" = "no-comp" ]; then
  exit 1
fi
"${sleep_bin}" 30
EOF
  cat > "${case_bin}/xdpyinfo" <<EOF
#!${bash_bin}
[ "${mode}" != "no-x11" ]
EOF
  cat > "${case_bin}/xprop" <<EOF
#!${bash_bin}
if [ "${mode}" = "no-x11" ] || [ "${mode}" = "no-wm" ]; then
  exit 1
fi
if [ "\${4:-}" = "_NET_SUPPORTING_WM_CHECK" ]; then
  echo "_NET_SUPPORTING_WM_CHECK(WINDOW): window id # 0x200001"
  exit 0
fi
if [ "\${5:-}" = "_NET_WM_NAME" ]; then
  echo '_NET_WM_NAME(UTF8_STRING) = "Openbox"'
  exit 0
fi
exit 1
EOF
  cat > "${case_dir}/probe" <<EOF
#!${bash_bin}
echo "called" >> "${case_dir}/probe.calls"
if [ "${mode}" = "full" ]; then
  "${cat_bin}" "${work}/x11-comp.json"
elif [ "${mode}" = "no-comp" ]; then
  "${cat_bin}" "${work}/x11-wm.json"
else
  "${cat_bin}" "${work}/x11-nowm.json"
fi
EOF
  chmod +x "${case_bin}/Xvfb" "${case_bin}/openbox" "${case_bin}/picom" "${case_bin}/xdpyinfo" "${case_bin}/xprop" "${case_dir}/probe"

  cp "${work}/x11-comp.json" "${case_out}/x11-xvfb-no-wm.json"
  cp "${work}/x11-comp.json" "${case_out}/x11-openbox.json"
  cp "${work}/x11-comp.json" "${case_out}/x11-openbox-picom.json"

  if (
    PATH="${case_bin}:${headless_path}"
    # shellcheck disable=SC1090
    source "$headless_script"
    # shellcheck disable=SC2034
    PROBE="${case_dir}/probe"
    # shellcheck disable=SC2034
    OUT="$case_out"
    # shellcheck disable=SC2034
    WAIT_ATTEMPTS=3
    # shellcheck disable=SC2034
    WAIT_INTERVAL=0.05
    # shellcheck disable=SC2329
    stop_all() {
      if [ -f "${case_dir}/pids" ]; then
        while IFS= read -r pid; do
          kill "$pid" 2> /dev/null || true
          wait "$pid" 2> /dev/null || true
        done < "${case_dir}/pids"
        rm -f "${case_dir}/pids"
      fi
    }
    trap stop_all EXIT
    run_x11_suite
    # shellcheck disable=SC2154
    echo "missing=${missing[*]-}"
    # shellcheck disable=SC2154
    echo "failed=${failed[*]-}"
    case "$mode" in
      no-x11)
        [ "${#missing[@]}" -eq 3 ] && [ "${#failed[@]}" -eq 0 ] \
          && [ ! -e "${case_dir}/probe.calls" ] \
          && [ ! -e "${case_out}/x11-xvfb-no-wm.json" ] \
          && [ ! -e "${case_out}/x11-openbox.json" ] \
          && [ ! -e "${case_out}/x11-openbox-picom.json" ]
        ;;
      no-wm)
        [ "${#missing[@]}" -eq 2 ] && [ "${#failed[@]}" -eq 0 ] \
          && [ -s "${case_out}/x11-xvfb-no-wm.json" ] \
          && [ ! -e "${case_out}/x11-openbox.json" ] \
          && [ ! -e "${case_out}/x11-openbox-picom.json" ]
        ;;
      no-comp)
        [ "${#missing[@]}" -eq 1 ] && [ "${#failed[@]}" -eq 0 ] \
          && [ -s "${case_out}/x11-xvfb-no-wm.json" ] \
          && [ -s "${case_out}/x11-openbox.json" ] \
          && [ ! -e "${case_out}/x11-openbox-picom.json" ]
        ;;
      full)
        [ "${#missing[@]}" -eq 0 ] && [ "${#failed[@]}" -eq 0 ] \
          && [ -s "${case_out}/x11-xvfb-no-wm.json" ] \
          && [ -s "${case_out}/x11-openbox.json" ] \
          && [ -s "${case_out}/x11-openbox-picom.json" ]
        ;;
    esac
  ) > "${case_dir}/out.log" 2>&1; then
    pass "headless x11 (${mode}): готовность и фильтрация сработали верно"
  else
    fail "headless x11 (${mode}): неожиданное поведение: $(cat "${case_dir}/out.log")"
  fi
}

for xmode in no-x11 no-wm no-comp full; do
  run_x11_case "$xmode"
done

# 3.7a Регрессия: wait_x11_compositor прекращает повторы сразу после таймаута пробы.
cdir=$(run_headless_check)
if [ "$has_gnu_timeout" -eq 0 ]; then
  if (
    PATH="$headless_path"
    # shellcheck disable=SC1090
    source "$headless_script"
    # shellcheck disable=SC2034
    PROBE="${cdir}/fake-probe"
    # shellcheck disable=SC2034
    OUT="${cdir}/out"
    # shellcheck disable=SC2034
    WAIT_ATTEMPTS=5
    # shellcheck disable=SC2034
    WAIT_INTERVAL=0.05
    # shellcheck disable=SC2034
    PROBE_TIMEOUT=1s
    # shellcheck disable=SC2034
    PROBE_KILL_AFTER=1s
    # shellcheck disable=SC2034
    COMPOSITOR_WAIT_BUDGET=30
    "$sleep_bin" 30 &
    dummy_pid=$!
    trap 'kill "$dummy_pid" 2> /dev/null || true; wait "$dummy_pid" 2> /dev/null || true' EXIT
    if STUB_TIMEOUT_LOG="${cdir}/timeout.calls" STUB_TIMEOUT_EXIT=137 \
       wait_x11_compositor :1 "$dummy_pid"; then
      exit 1
    fi
    calls=$(count_lines "${cdir}/timeout.calls")
    echo "calls=${calls}"
    [ "$calls" -eq 1 ]
  ) > "${cdir}/out.log" 2>&1; then
    pass "headless: wait_x11_compositor прекращает повторы после таймаута (заглушка)"
  else
    fail "headless: wait_x11_compositor не остановился после таймаута: $(cat "${cdir}/out.log")"
  fi
else
  if (
    PATH="$headless_path"
    # shellcheck disable=SC1090
    source "$headless_script"
    # shellcheck disable=SC2034
    PROBE="${cdir}/fake-probe"
    # shellcheck disable=SC2034
    OUT="${cdir}/out"
    # shellcheck disable=SC2034
    WAIT_ATTEMPTS=5
    # shellcheck disable=SC2034
    WAIT_INTERVAL=0.05
    # shellcheck disable=SC2034
    PROBE_TIMEOUT=1s
    # shellcheck disable=SC2034
    PROBE_KILL_AFTER=1s
    # shellcheck disable=SC2034
    COMPOSITOR_WAIT_BUDGET=30
    "$sleep_bin" 30 &
    dummy_pid=$!
    trap 'kill "$dummy_pid" 2> /dev/null || true; wait "$dummy_pid" 2> /dev/null || true' EXIT
    start_sec=$SECONDS
    if STUB_CALLS_LOG="${cdir}/calls" STUB_TRAP_TERM=1 STUB_SLEEP=15 \
       STUB_FILE="${work}/x11-wm.json" STUB_EXIT=0 wait_x11_compositor :1 "$dummy_pid"; then
      exit 1
    fi
    elapsed=$((SECONDS - start_sec))
    calls=$(count_lines "${cdir}/calls")
    echo "calls=${calls} elapsed=${elapsed}"
    [ "$calls" -eq 1 ] && [ "$elapsed" -lt 10 ]
  ) > "${cdir}/out.log" 2>&1; then
    pass "headless: wait_x11_compositor прекращает повторы сразу после таймаута пробы"
  else
    fail "headless: wait_x11_compositor повторял зависшую пробу: $(cat "${cdir}/out.log")"
  fi
fi

# 3.7b Регрессия: wait_x11_compositor ограничен общим бюджетом времени.
cdir=$(run_headless_check)
if (
  PATH="$headless_path"
  # shellcheck disable=SC1090
  source "$headless_script"
  # shellcheck disable=SC2034
  PROBE="${cdir}/fake-probe"
  # shellcheck disable=SC2034
  OUT="${cdir}/out"
  # shellcheck disable=SC2034
  WAIT_ATTEMPTS=20
  # shellcheck disable=SC2034
  WAIT_INTERVAL=0.05
  # shellcheck disable=SC2034
  COMPOSITOR_WAIT_BUDGET=1
  "$sleep_bin" 30 &
  dummy_pid=$!
  trap 'kill "$dummy_pid" 2> /dev/null || true; wait "$dummy_pid" 2> /dev/null || true' EXIT
  if STUB_CALLS_LOG="${cdir}/calls" STUB_SLEEP=1 \
     STUB_FILE="${work}/x11-wm.json" STUB_EXIT=0 wait_x11_compositor :1 "$dummy_pid"; then
    exit 1
  fi
  calls=$(count_lines "${cdir}/calls")
  echo "calls=${calls}"
  [ "$calls" -ge 1 ] && [ "$calls" -lt 5 ]
) > "${cdir}/out.log" 2>&1; then
  pass "headless: wait_x11_compositor соблюдает общий бюджет времени"
else
  fail "headless: wait_x11_compositor превысил бюджет времени: $(cat "${cdir}/out.log")"
fi

# 3.8 Регрессия: ошибка подготовки в main() не оставляет старые отчёты в OUT.
cdir=$(run_headless_check)
if (
  PATH="$headless_path"
  # shellcheck disable=SC1090
  source "$headless_script"
  # shellcheck disable=SC2034
  PROBE_SRC="${cdir}/does-not-exist"
  # shellcheck disable=SC2034
  PROBE="${cdir}/probe-dst"
  # shellcheck disable=SC2034
  OUT="${cdir}/out"
  # shellcheck disable=SC2154
  for env_name in "${EXPECTED_ENVS[@]}"; do
    cp "${work}/x11-comp.json" "${OUT}/${env_name}.json"
  done
  if ( main ); then
    echo "expected main to fail"
    exit 1
  fi
  for env_name in "${EXPECTED_ENVS[@]}"; do
    [ ! -e "${OUT}/${env_name}.json" ] || { echo "stale left: ${env_name}.json"; exit 1; }
  done
) > "${cdir}/out.log" 2>&1; then
  pass "headless: ошибка подготовки в main() удаляет предыдущие отчёты"
else
  fail "headless: старые отчёты пережили ошибку подготовки: $(cat "${cdir}/out.log")"
fi

# 3.9 Временных .partial файлов не осталось.
if [ -z "$(find "$work" -name '*.partial' -print)" ]; then
  pass "временных .partial файлов не осталось"
else
  fail "в ${work} остались .partial файлы"
fi

if [ "$failures" -gt 0 ]; then
  echo "Провалено проверок: ${failures}"
  exit 1
fi
echo "Все проверки скриптов пробы пройдены"
