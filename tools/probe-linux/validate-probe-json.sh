#!/usr/bin/env bash
# Единый строгий RFC 8259 валидатор JSON-отчётов pigeon-probe (#66).
#
#   source validate-probe-json.sh
#   validate_probe_json <файл> [ожидаемая-сессия] [ожидаемая-роль]
#
# Не использует jq: jq 1.7 принимает нестандартные JSON-значения (NaN, Infinity, -Infinity и числа
# с ведущим нулём вроде 0123). Вместо этого применяет строгий парсер Python 3 (json.loads с отказом
# от констант NaN/Infinity) или Node.js (JSON.parse). Чтение идёт через stdin, чтобы избежать
# преобразования путей MSYS2 в Windows-инструментах.
#
# Возвращает: 0 — валидно (уровень L0–L3 в stdout без перевода строки), 1 — невалидный отчёт,
# 2 — ни один строгий парсер не найден.

validate_probe_json() {
  local file=$1
  local expected_session=${2:-}
  local expected_role=${3:-any}

  local py
  for py in python3 python; do
    if command -v "$py" > /dev/null 2>&1 \
       && "$py" -c 'import json, sys; sys.exit(0 if sys.version_info[0] >= 3 else 1)' > /dev/null 2>&1; then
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

expected_session = os.environ.get("EXPECTED_SESSION", "")
role = os.environ.get("EXPECTED_ROLE", "any")
env = data.get("environment")

if expected_session:
    if not isinstance(env, dict) or env.get("session") != expected_session:
        sys.exit(1)

if role == "any":
    pass
elif role == "wm":
    if not isinstance(env, dict):
        sys.exit(1)
    comp = env.get("compositor")
    if not isinstance(comp, str) or not comp:
        sys.exit(1)
elif role == "compositor":
    if not isinstance(env, dict):
        sys.exit(1)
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
const expectedSession = process.env.EXPECTED_SESSION || "";
const role = process.env.EXPECTED_ROLE || "any";
const env = data.environment;
if (expectedSession) {
  if (!env || typeof env !== "object" || Array.isArray(env) || env.session !== expectedSession) {
    process.exit(1);
  }
}
if (role === "any") {
  // ok
} else if (role === "wm") {
  if (!env || typeof env !== "object" || Array.isArray(env)
      || typeof env.compositor !== "string" || env.compositor.length === 0) {
    process.exit(1);
  }
} else if (role === "compositor") {
  if (!env || typeof env !== "object" || Array.isArray(env)
      || typeof env.compositor !== "string" || env.compositor.length === 0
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
