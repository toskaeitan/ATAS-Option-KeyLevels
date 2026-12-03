#!/bin/bash
# Explicit local/server entrypoint; all additional server flags pass through.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PY="${ATAS_OPTION_PYTHON:-$ROOT/.venv/bin/python}"
[ -x "$PY" ] || { echo "Create .venv or set ATAS_OPTION_PYTHON" >&2; exit 2; }
exec "$PY" -W ignore "$ROOT/engine/server.py" "$@"
