#!/bin/bash
# Offline synthetic fixtures; the HTTP contract test uses loopback only.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"
PY="${ATAS_OPTION_PYTHON:-$ROOT/.venv/bin/python}"
[ -x "$PY" ] || { echo "Create .venv or set ATAS_OPTION_PYTHON" >&2; exit 2; }
# Bypass macOS/system HTTP proxies for the temporary loopback contract server.
export NO_PROXY=127.0.0.1,localhost,::1 no_proxy=127.0.0.1,localhost,::1
"$PY" scripts/test-extraction.py
"$PY" -m unittest discover -s engine/tests -v
bash "$ROOT/scripts/test-core.sh"
if command -v swiftc >/dev/null 2>&1; then
  mkdir -p "$ROOT/.build"
  swiftc native/HealthStatus.swift native/tests/HealthStatusTests.swift -o "$ROOT/.build/health-tests"
  "$ROOT/.build/health-tests"
fi
