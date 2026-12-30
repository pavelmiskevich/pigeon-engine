#!/usr/bin/env bash
# Проба возможностей платформы для CI (#66).
#
#   tools/ci/capability-probe.sh <имя-пробы>
#
# Отчёт пишется во временный файл и становится артефактом только после строгой RFC 8259 проверки
# (ровно один корневой объект и поле level из L0–L3) через общий валидатор
# tools/probe-linux/validate-probe-json.sh. Предыдущий отчёт удаляется до запуска пробы, чтобы
# падение или битый вывод не оставляли устаревший результат.
# Пустой, битый или текстовый отчёт — предупреждение в шаге и отсутствие файла: по этим
# артефактам заполняется docs/platform/capability-matrix.md, и «проверено» там, где проба не
# состоялась, хуже отсутствия строки.
#
# Падение пробы сборку не валит (на раннере без экрана проба вправе не состояться), но и не
# выдаётся за результат. Отсутствие JSON-парсера или ошибка удаления/сохранения отчёта валят шаг:
# иначе битый файл или потерянный отчёт могут пройти незамеченными.
# Итог пишется в $GITHUB_STEP_SUMMARY прямо здесь: второй запуск пробы ради саммари удваивает
# работу и отрабатывает даже после отказа пробы.
#
# macOS: там /bin/bash 3.2 в UTF-8 locale включает байт 0xC2 следующего за именем символа в имя
# переменной, поэтому после $имя всюду держим braced-форму ${имя}; сторожит это
# tools/ci/test-capability-probe.sh.
set -uo pipefail

name=${1:?usage: capability-probe.sh <имя-пробы>}
report="${name}.json"
partial="${report}.partial"
trap 'rm -f "$partial"' EXIT

# Строка в саммари шага, когда запуск идёт в GitHub Actions; локально переменная не задана.
summary() {
  if [ -n "${GITHUB_STEP_SUMMARY:-}" ]; then
    printf '%s\n' "$1" >> "$GITHUB_STEP_SUMMARY"
  fi
}

script_src=${BASH_SOURCE[0]}
if [ "$script_src" = "${script_src%/*}" ]; then
  script_dir="."
else
  script_dir="${script_src%/*}"
fi
script_dir=$(cd "$script_dir" && pwd)
# shellcheck disable=SC1091
source "${script_dir}/../probe-linux/validate-probe-json.sh"

if ! rm -f "$report" "$partial"; then
  echo "::error::не удалось удалить предыдущий отчёт ${report} перед пробой «${name}»" >&2
  summary "Проба «${name}»: не удалось очистить предыдущий отчёт ${report}"
  exit 1
fi

code=0
dotnet run --project tools/Pigeon.Probe -c Release --no-build -- --json > "$partial" || code=$?
if [ "$code" -ne 0 ]; then
  echo "::warning::pigeon-probe для «${name}» завершилась с кодом ${code} — ${report} не сохранён"
  summary "Проба «${name}»: не состоялась (код ${code}), отчёт не сохранён"
  exit 0
fi

val_code=0
level=$(validate_probe_json "$partial") || val_code=$?
level=$(printf '%s' "$level" | LC_ALL=C tr -d '\r\n')

if [ "$val_code" -eq 2 ]; then
  echo "::error::не найден строгий JSON-парсер (python3, python или node) для проверки отчёта «${name}»" >&2
  summary "Проба «${name}»: не найден строгий JSON-парсер, отчёт не сохранён"
  exit 1
fi
if [ "$val_code" -ne 0 ] || [ -z "$level" ]; then
  echo "::warning::отчёт пробы «${name}» пустой, текстовый или невалидный JSON — ${report} не сохранён"
  summary "Проба «${name}»: отчёт пустой, текстовый или невалидный JSON — не сохранён"
  exit 0
fi

if ! mv "$partial" "$report"; then
  rm -f "$partial" "$report"
  echo "::error::не удалось сохранить отчёт пробы «${name}» в ${report}" >&2
  summary "Проба «${name}»: ошибка сохранения отчёта ${report}"
  exit 1
fi

echo "Проба «${name}»: уровень ${level}, отчёт ${report}"
summary "Проба «${name}»: уровень ${level}, полный отчёт — в артефакте ${report}"
