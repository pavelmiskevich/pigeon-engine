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
# выдаётся за результат. Рядом кладётся текстовый отчёт для $GITHUB_STEP_SUMMARY — см. ci.yml.
set -uo pipefail

name=${1:?usage: capability-probe.sh <имя-пробы>}
report="$name.json"
partial="$report.partial"
trap 'rm -f "$partial"' EXIT

code=0
dotnet run --project tools/Pigeon.Probe -c Release --no-build -- --json > "$partial" || code=$?
if [ "$code" -ne 0 ]; then
  echo "::warning::pigeon-probe для «$name» завершилась с кодом $code — $report не сохранён"
  exit 0
fi

# Отчёт обязан быть непустым, заканчиваться на `}` и содержать уровень: текстовый или обрезанный
# вывод иначе выглядит как состоявшаяся проба. Проверка одинакова на всех образах раннеров, а jq
# поверх неё проверяет структуру JSON там, где он есть.
last=$(tail -c 40 "$partial" 2> /dev/null | tr -d '[:space:]' | tail -c 1)
if [ ! -s "$partial" ] || [ "$last" != "}" ] || ! grep -Eq '"level":[[:space:]]*"L[0-3]"' "$partial"; then
  echo "::warning::отчёт пробы «$name» пустой, текстовый или обрезанный — $report не сохранён"
  exit 0
fi
if command -v jq > /dev/null 2>&1 && ! jq -e '.level' "$partial" > /dev/null 2>&1; then
  echo "::warning::отчёт пробы «$name» — не валидный JSON — $report не сохранён"
  exit 0
fi

level=$(grep -Eo '"level":[[:space:]]*"L[0-3]"' "$partial" | head -1 | tr -dc 'L0-3')
mv "$partial" "$report"
echo "Проба «$name»: уровень ${level:-?}, отчёт $report"
