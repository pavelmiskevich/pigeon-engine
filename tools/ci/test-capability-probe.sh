#!/usr/bin/env bash
# Проверки скриптов пробы (#66): формат под bash 3.2 с macOS и поведение на заглушке dotnet.
#
#   tools/ci/test-capability-probe.sh
#
# Формат: /bin/bash 3.2 на macOS в UTF-8 locale включает байт 0xC2 следующего за именем символа
# (например закрывающей «»») в имя переменной, и «$name» падает с unbound variable. Поэтому после
# $имя внутри строк не должно стоять небайт ASCII — только ${имя}. Проверка ниже сторожит это во
# всех скриптах пробы; в комментариях тоже держим braced-форму, чтобы правило было без исключений.
#
# Поведение: capability-probe.sh прогоняется с заглушкой dotnet на валидном, пустом, обрезанном,
# текстовом отчёте и на ненулевом коде — в артефакты должен уходить только валидный JSON, а итог —
# попадать в $GITHUB_STEP_SUMMARY без второго запуска пробы. На macOS шаг CI исполняет это тем же
# /bin/bash 3.2, на котором падает сама проба.
set -u

here=$(cd "$(dirname "$0")" && pwd)
scripts="$here/capability-probe.sh $here/../probe-linux/run-headless.sh $here/test-capability-probe.sh"
failures=0

fail() {
  echo "FAIL: $1"
  failures=$((failures + 1))
}

pass() {
  echo "ok:   $1"
}

# --- 1. Формат для bash 3.2: $имя не должен следовать сразу за ним небайт ASCII ---
# LC_ALL=C — чтобы байты >= 0x80 не считались печатными; tr -d '\r' — страховка от CRLF.
# Матч ищем только до первого «#»: всё после него — комментарий, его bash не разбирает.
check_format() {
  local file=$1 hits
  hits=$(LC_ALL=C tr -d '\r' < "$file" | LC_ALL=C grep -nE '^[^#]*\$[A-Za-z_][A-Za-z0-9_]*[^ -~]') || hits=""
  if [ -n "$hits" ]; then
    fail "$file: \$имя без { } сразу перед не-ASCII (bash 3.2 на macOS сломается):"
    echo "$hits"
  else
    pass "$file: после \$имя только braced-форма или ASCII"
  fi
}

for script in $scripts; do
  check_format "$script"
done

# --- 2. Поведение capability-probe.sh на заглушке dotnet ---
work=$(mktemp -d) || exit 1
trap 'rm -rf "$work"' EXIT
stub="$work/bin"
mkdir -p "$stub"
cat > "$stub/dotnet" <<'EOF'
#!/usr/bin/env bash
cat "${STUB_FILE:?}"
exit "${STUB_EXIT:-0}"
EOF
chmod +x "$stub/dotnet"

summary="$work/step-summary.md"
probe_script="$here/capability-probe.sh"

# run_probe <файл-ответ> <код-выхода> — итоговый код capability-probe.sh; отчёт и вывод в $work.
run_probe() {
  rm -f "$work/probe-smoke.json" "$work/probe-smoke.json.partial"
  : > "$summary"
  ( cd "$work" && env PATH="$stub:$PATH" STUB_FILE="$1" STUB_EXIT="$2" \
      GITHUB_STEP_SUMMARY="$summary" bash "$probe_script" probe-smoke ) > "$work/out.log" 2>&1
}

# Ответы пробы: валидный JSON с кириллицей в конце (разрезанная tail кириллица — как в CI),
# пустой, обрезанный, текстовый, JSON с неверным уровнем.
cat > "$work/valid.json" <<'EOF'
{
  "environment": { "os": "macos", "session": "aqua", "проверка": "кириллица в конце файла" },
  "level": "L2",
  "monitors": []
}
EOF
: > "$work/empty.txt"
printf '{\n  "environment": { "os": "linux" },\n  "level": "L2",\n  "monitors": [\n' > "$work/truncated.json"
printf 'Уровень: L2 (DesktopEnhanced)\nМониторы (1):\n' > "$work/text.txt"
printf '{ "level": "L9", "monitors": [] }\n' > "$work/badlevel.json"

# 1) Валидный JSON: код 0, артефакт есть, уровень в саммари.
run_probe "$work/valid.json" 0
if [ $? -eq 0 ] && [ -s "$work/probe-smoke.json" ] && grep -q "уровень L2" "$summary"; then
  pass "валидный JSON: отчёт сохранён, саммари заполнен"
else
  fail "валидный JSON: ожидаем отчёт и «уровень L2» в саммари; вывод: $(cat "$work/out.log")"
fi

# 2) Пустой вывод: кода артефакта нет, в саммари — что не сохранён.
run_probe "$work/empty.txt" 0
if [ $? -eq 0 ] && [ ! -e "$work/probe-smoke.json" ] && grep -q "не сохранён" "$summary"; then
  pass "пустой отчёт: артефакта нет, предупреждение в саммари"
else
  fail "пустой отчёт: ожидаем отсутствия probe-smoke.json; вывод: $(cat "$work/out.log")"
fi

# 3) Обрезанный JSON (нет закрывающей скобки): артефакта нет.
run_probe "$work/truncated.json" 0
if [ $? -eq 0 ] && [ ! -e "$work/probe-smoke.json" ]; then
  pass "обрезанный JSON: артефакта нет"
else
  fail "обрезанный JSON: ожидаем отсутствия probe-smoke.json; вывод: $(cat "$work/out.log")"
fi

# 4) Текстовый отчёт вместо JSON: артефакта нет.
run_probe "$work/text.txt" 0
if [ $? -eq 0 ] && [ ! -e "$work/probe-smoke.json" ]; then
  pass "текстовый отчёт: артефакта нет"
else
  fail "текстовый отчёт: ожидаем отсутствия probe-smoke.json; вывод: $(cat "$work/out.log")"
fi

# 5) dotnet завершился ненулевым кодом: артефакта нет, проба сборку не валит.
run_probe "$work/valid.json" 7
if [ $? -eq 0 ] && [ ! -e "$work/probe-smoke.json" ] && grep -q "не сохранён" "$summary"; then
  pass "код 7 у dotnet: артефакта нет, код выхода 0"
else
  fail "код 7 у dotnet: ожидаем отсутствия probe-smoke.json; вывод: $(cat "$work/out.log")"
fi

# 6) JSON с уровнем вне L0–L3: артефакта нет.
run_probe "$work/badlevel.json" 0
if [ $? -eq 0 ] && [ ! -e "$work/probe-smoke.json" ]; then
  pass "уровень L9: артефакта нет"
else
  fail "уровень L9: ожидаем отсутствия probe-smoke.json; вывод: $(cat "$work/out.log")"
fi

# 7) .partial не остаётся ни при одном исходе.
if [ -z "$(ls -A "$work" | grep '\.partial$' || true)" ]; then
  pass "временных .partial файлов не осталось"
else
  fail "в $work остались .partial файлы"
fi

if [ "$failures" -gt 0 ]; then
  echo "Провалено проверок: $failures"
  exit 1
fi
echo "Все проверки скриптов пробы пройдены"
