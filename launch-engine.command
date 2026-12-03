#!/bin/zsh
# Starts the key-level engine for the ATAS X indicator "CR option key levels". Close the window to stop it.
HERE="${0:A:h}"
PY="${ATAS_OPTION_PYTHON:-$HERE/.venv/bin/python}"
[[ -x "$PY" ]] || { print -u2 "找不到 Python 环境: $PY"; read -k1; exit 1; }
if curl -s -m 2 http://127.0.0.1:47615/v1/health >/dev/null; then print "关键位引擎已在运行 (127.0.0.1:47615)"; read -k1; exit 0; fi
exec "$PY" -W ignore "$HERE/engine/server.py" "$@"
