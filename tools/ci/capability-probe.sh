#!/usr/bin/env bash
# Проба возможностей платформы для CI (#66).
#
#   tools/ci/capability-probe.sh <имя-пробы>
#
# Отчёт пишется во временный файл и становится артефактом только если это действительно JSON с
# полем level. Пустой или текстовый отчёт — предупреждение в шаге и отсутствие файла: по этим
# артефактам заполняется docs/platform/capability-matrix.md, и «проверено» там, где проба не
# состоялась, хуже отсутствия строки.
#
# Падение пробы сборку не валит (на раннере без экрана проба вправе не состояться), но и не
# выдаётся за результат. Итог пишется в $GITHUB_STEP_SUMMARY прямо здесь: второй запуск пробы
# ради саммари удваивает работу и отрабатывает даже после отказа пробы.
#
# macOS: там /bin/bash 3.2 в UTF-8 locale включает байт 0xC2 следующего за именем символа в имя
# переменной, поэтому после $имя всюду держим braced-форму ${имя}; сторожит это
# tools/ci/test-capability-probe.sh.
set -uo pipefail

name=${1:?usage: capability-probe.sh <имя-пробы>}
report="$name.json"
partial="$report.partial"
trap 'rm -f "$partial"' EXIT

# Строка в саммари шага, когда запуск идёт в GitHub Actions; локально переменная не задана.
summary() {
  if [ -n "${GITHUB_STEP_SUMMARY:-}" ]; then
    printf '%s\n' "$1" >> "$GITHUB_STEP_SUMMARY"
  fi
}

code=0
dotnet run --project tools/Pigeon.Probe -c Release --no-build -- --json > "$partial" || code=$?
if [ "$code" -ne 0 ]; then
  echo "::warning::pigeon-probe для «${name}» завершилась с кодом $code — ${report} не сохранён"
  summary "Проба «${name}»: не состоялась (код $code), отчёт не сохранён"
  exit 0
fi

# Отчёт обязан быть непустым, заканчиваться на `}` и содержать уровень: текстовый или обрезанный
# вывод иначе выглядит как состоявшаяся проба. Проверка одинакова на всех образах раннеров, а jq
# поверх неё проверяет структуру JSON там, где он есть. LC_ALL=C — чтобы BSD tr на macOS не падал
# с «Illegal byte sequence», когда tail -c 40 разрезал кириллический символ UTF-8 пополам.
last=$(tail -c 40 "$partial" 2> /dev/null | LC_ALL=C tr -d '[:space:]' | LC_ALL=C tail -c 1)
if [ ! -s "$partial" ] || [ "$last" != "}" ] || ! grep -Eq '"level":[[:space:]]*"L[0-3]"' "$partial"; then
  echo "::warning::отчёт пробы «${name}» пустой, текстовый или обрезанный — ${report} не сохранён"
  summary "Проба «${name}»: отчёт пустой, текстовый или обрезанный — не сохранён"
  exit 0
fi
if command -v jq > /dev/null 2>&1 && ! jq -e '.level | test("^L[0-3]$")' "$partial" > /dev/null 2>&1; then
  echo "::warning::отчёт пробы «${name}» — не валидный JSON — ${report} не сохранён"
  summary "Проба «${name}»: отчёт не является валидным JSON — не сохранён"
  exit 0
fi

level=$(grep -Eo '"level":[[:space:]]*"L[0-3]"' "$partial" | head -1 | LC_ALL=C tr -dc 'L0-3')
mv "$partial" "$report"
echo "Проба «${name}»: уровень ${level:-?}, отчёт $report"
summary "Проба «${name}»: уровень ${level:-?}, полный отчёт — в артефакте $report"
