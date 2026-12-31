#!/usr/bin/env bash
# Ловец флейков: повторяет полный прогон решения заданное число раз и сообщает тесты со
# смешанными исходами (#145).
#
#   tools/ci/catch-flakes.sh [--runs <N>] [--config <cfg>] [--solution <path>] [--no-build]
#
# Совместим с /bin/bash 3.2 (macOS): без ассоциативных массивов и с braced-формой ${имя}.
set -uo pipefail

runs=8
config="Release"
solution="PigeonEngine.slnx"
no_build=0

while [ "$#" -gt 0 ]; do
  case "$1" in
    --runs)
      if [ "$#" -lt 2 ]; then
        echo "Ошибка: не указано значение для --runs" >&2
        exit 2
      fi
      runs="$2"
      shift 2
      ;;
    --config)
      if [ "$#" -lt 2 ]; then
        echo "Ошибка: не указано значение для --config" >&2
        exit 2
      fi
      config="$2"
      shift 2
      ;;
    --solution)
      if [ "$#" -lt 2 ]; then
        echo "Ошибка: не указано значение для --solution" >&2
        exit 2
      fi
      solution="$2"
      shift 2
      ;;
    --no-build)
      no_build=1
      shift
      ;;
    -h|--help)
      echo "usage: catch-flakes.sh [--runs <N>] [--config <cfg>] [--solution <path>] [--no-build]"
      exit 0
      ;;
    *)
      echo "Ошибка: неизвестный параметр $1" >&2
      exit 2
      ;;
  esac
done

case "${runs}" in
  ''|*[!0-9]*)
    echo "Ошибка: --runs должен быть целым числом >= 1 (получено: ${runs})" >&2
    exit 2
    ;;
esac

if [ "${runs}" -lt 1 ]; then
  echo "Ошибка: --runs должен быть >= 1 (получено: ${runs})" >&2
  exit 2
fi

if [ "${no_build}" -eq 0 ]; then
  if ! dotnet build "${solution}" -c "${config}"; then
    echo "Ошибка сборки ${solution} (${config})" >&2
    exit 1
  fi
fi

work=$(mktemp -d) || exit 1
trap 'rm -rf "${work}"' EXIT

all_failed="${work}/all-failed.txt"
unparsed="${work}/unparsed.txt"
: > "${all_failed}"
: > "${unparsed}"

passed_runs=0
failed_runs=0

i=1
while [ "${i}" -le "${runs}" ]; do
  run_log="${work}/run-${i}.log"
  run_failed="${work}/run-${i}.failed"
  rc=0
  dotnet test --solution "${solution}" -c "${config}" --no-build > "${run_log}" 2>&1 || rc=$?

  LC_ALL=C tr -d '\r' < "${run_log}" \
    | LC_ALL=C sed -nE 's/^[[:space:]]*failed[[:space:]]+([^[:space:]()]+).*/\1/p' \
    | LC_ALL=C sort -u > "${run_failed}"

  if [ "${rc}" -eq 0 ]; then
    passed_runs=$((passed_runs + 1))
    echo "run ${i}/${runs}: ok"
  else
    failed_runs=$((failed_runs + 1))
    count=$(LC_ALL=C wc -l < "${run_failed}" | LC_ALL=C tr -d '[:space:]')
    echo "run ${i}/${runs}: failed (rc=${rc}, failed_tests=${count})"
    if [ "${count}" -gt 0 ]; then
      cat "${run_failed}" >> "${all_failed}"
    else
      echo "run ${i}: exit ${rc} (имена упавших тестов не распознаны)" >> "${unparsed}"
    fi
  fi
  i=$((i + 1))
done

echo "---"
echo "Итого прогонов: ${runs} (успешно: ${passed_runs}, с падениями: ${failed_runs})"

flaky_count=0
consistent_count=0

if [ -s "${all_failed}" ]; then
  counts_file="${work}/counts.txt"
  LC_ALL=C sort "${all_failed}" | LC_ALL=C uniq -c > "${counts_file}"

  echo "Тесты со смешанными исходами (флейки):"
  while read -r fail_count test_name; do
    if [ "${fail_count}" -lt "${runs}" ]; then
      pass_count=$((runs - fail_count))
      echo "  FLAKY: ${test_name} (упал ${fail_count}/${runs}, прошёл ${pass_count}/${runs})"
      flaky_count=$((flaky_count + 1))
    fi
  done < "${counts_file}"
  if [ "${flaky_count}" -eq 0 ]; then
    echo "  нет"
  fi

  echo "Стабильно падающие тесты:"
  while read -r fail_count test_name; do
    if [ "${fail_count}" -eq "${runs}" ]; then
      echo "  FAILED: ${test_name} (упал ${fail_count}/${runs})"
      consistent_count=$((consistent_count + 1))
    fi
  done < "${counts_file}"
  if [ "${consistent_count}" -eq 0 ]; then
    echo "  нет"
  fi
fi

if [ -s "${unparsed}" ]; then
  echo "Нераспознанные падения:"
  cat "${unparsed}"
fi

if [ "${failed_runs}" -gt 0 ]; then
  exit 1
fi
exit 0
