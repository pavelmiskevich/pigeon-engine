#!/usr/bin/env bash
# Последовательная проверка тайминг-бюджета S0.4 вне параллельного прогона решения (#145).
#
#   tools/ci/timing-budget.sh [--config <cfg>] [--no-build]
#
# Совместим с /bin/bash 3.2 (macOS): без ассоциативных массивов и с braced-формой ${имя}.
set -uo pipefail

config="Release"
no_build=0

while [ "$#" -gt 0 ]; do
  case "$1" in
    --config)
      if [ "$#" -lt 2 ]; then
        echo "Ошибка: не указано значение для --config" >&2
        exit 2
      fi
      config="$2"
      shift 2
      ;;
    --no-build)
      no_build=1
      shift
      ;;
    -h|--help)
      echo "usage: timing-budget.sh [--config <cfg>] [--no-build]"
      exit 0
      ;;
    *)
      echo "Ошибка: неизвестный параметр $1" >&2
      exit 2
      ;;
  esac
done

project="tests/Pigeon.World.Desktop.Tests"

if [ "${no_build}" -eq 0 ]; then
  if ! dotnet build "${project}" -c "${config}"; then
    echo "Ошибка сборки ${project} (${config})" >&2
    exit 1
  fi
fi

log=$(mktemp) || exit 1
trap 'rm -f "${log}"' EXIT

rc=0
dotnet run --project "${project}" -c "${config}" --no-build -- \
  -explicit only -trait "Category=TimingBudget" -parallelMode none -maxThreads 1 -noLogo -noColor \
  > "${log}" 2>&1 || rc=$?

cat "${log}"

if [ "${rc}" -ne 0 ]; then
  echo "Тайминг-бюджет не пройден (код ${rc})" >&2
  exit "${rc}"
fi

summary_line=$(LC_ALL=C tr -d '\r' < "${log}" | LC_ALL=C grep -E 'Total:[[:space:]]*[0-9]+' | tail -n 1)
if [ -z "${summary_line}" ]; then
  echo "Ошибка: не найдена итоговая строка xUnit (Total: N) — фильтр тайминг-бюджета мог не сработать" >&2
  exit 1
fi

total=$(printf '%s\n' "${summary_line}" | LC_ALL=C sed -nE 's/.*Total:[[:space:]]*([0-9]+).*/\1/p')
errors=$(printf '%s\n' "${summary_line}" | LC_ALL=C sed -nE 's/.*Errors:[[:space:]]*([0-9]+).*/\1/p')
failed=$(printf '%s\n' "${summary_line}" | LC_ALL=C sed -nE 's/.*Failed:[[:space:]]*([0-9]+).*/\1/p')
skipped=$(printf '%s\n' "${summary_line}" | LC_ALL=C sed -nE 's/.*Skipped:[[:space:]]*([0-9]+).*/\1/p')

if [ -z "${total}" ] || [ "${total}" -lt 1 ]; then
  echo "Ошибка: ни один тест тайминг-бюджета не выполнен (${summary_line})" >&2
  exit 1
fi
if [ "${errors:-0}" -ne 0 ] || [ "${failed:-0}" -ne 0 ] || [ "${skipped:-0}" -ne 0 ]; then
  echo "Ошибка: неожиданный итог тайминг-бюджета (${summary_line})" >&2
  exit 1
fi

echo "Тайминг-бюджет пройден последовательно: выполнено ${total} тест(ов)."
exit 0
