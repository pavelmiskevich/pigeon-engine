#!/usr/bin/env bash
# Проба возможностей платформы для CI (#66).
#
#   tools/ci/capability-probe.sh <имя-пробы>
#
# Отчёт пишется во временный файл и становится артефактом только после строгой проверки
# JSON-парсером (ровно один корневой объект и поле level из L0–L3). Предыдущий отчёт удаляется
# до запуска пробы, чтобы падение или битый вывод не оставляли устаревший результат.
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

# Проверяет, что файл — ровно один корневой JSON-объект с level в L0..L3.
# Возвращает: 0 — валидно (уровень в stdout), 1 — невалидно, 2 — нет JSON-парсера.
# Читает через stdin, чтобы избежать преобразования путей MSYS2 в Windows-инструментах.
validate_probe_json() {
  local file=$1
  if command -v jq > /dev/null 2>&1; then
    if jq -ers '
      if (length == 1)
         and (.[0] | type == "object")
         and (.[0].level | type == "string")
         and (.[0].level == "L0" or .[0].level == "L1" or .[0].level == "L2" or .[0].level == "L3")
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
      "$py" -c '
import json, sys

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
sys.stdout.buffer.write(level.encode("ascii"))
' < "$file" 2> /dev/null
      return $?
    fi
  done

  if command -v node > /dev/null 2>&1 && node -e 'process.exit(0)' > /dev/null 2>&1; then
    node -e '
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
process.stdout.write(data.level);
' < "$file" 2> /dev/null
    return $?
  fi

  return 2
}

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
  echo "::error::не найден JSON-парсер (jq, python3, python или node) для проверки отчёта «${name}»" >&2
  summary "Проба «${name}»: не найден JSON-парсер, отчёт не сохранён"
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
