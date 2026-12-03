#!/bin/zsh
# Native masked input and own Keychain item; no credential is passed to this script.
set -euo pipefail
HERE="${0:A:h}"
PY="${CR_NQ_PYTHON:-${ATAS_OPTION_PYTHON:-$HERE/.venv/bin/python}}"
[[ -x "$PY" ]] || { print -u2 "找不到 Python；请设置 CR_NQ_PYTHON。"; exit 1; }
"$PY" -c 'import numpy, scipy, pandas, databento' || exit 1
APP="$HOME/.local/share/atas-option-keylevels/Chrono NQ Engine.app"
mkdir -p "$APP/Contents/MacOS"
BIN="$APP/Contents/MacOS/ChronoNQEngine"
if [[ ! -x "$BIN" || "$HERE/native/NqEngineLauncher.swift" -nt "$BIN" || "$HERE/native/HealthStatus.swift" -nt "$BIN" || "$HERE/native/OPRAKeyStore.swift" -nt "$BIN" ]]; then
  swiftc -O "$HERE/native/NqEngineLauncher.swift" "$HERE/native/HealthStatus.swift" "$HERE/native/OPRAKeyStore.swift" -o "$BIN.build"
  mv "$BIN.build" "$BIN"
fi
"$PY" - "$APP/Contents/Info.plist" "$HERE" "$PY" <<'PYTHON'
import plistlib, sys
from pathlib import Path
Path(sys.argv[1]).write_bytes(plistlib.dumps({
    "CFBundleExecutable": "ChronoNQEngine", "CFBundleIdentifier": "com.chrono.atas-option-keylevels.nq-engine",
    "CFBundleName": "Chrono NQ Engine", "NSHighResolutionCapable": True,
    "CFBundleShortVersionString": "1.4.0", "CFBundleVersion": "2",
    "LSMultipleInstancesProhibited": True,
    "ChronoEngineRoot": sys.argv[2], "ChronoPython": sys.argv[3],
}))
PYTHON
if [[ "${1:-}" == "--prepare-only" ]]; then
  print "$APP"
  exit 0
fi
exec open "$APP"
