#!/bin/zsh
# Copies the built indicator into ATAS X's custom indicator folder (ATAS X watches it and hot-loads the DLL).
set -eu
HERE="${0:A:h}"
SRC="$HERE/plugin/out/CR.OptionKeyLevels.dll"
DEST="$HOME/Library/Application Support/ATAS/Indicators"
[[ -f "$SRC" ]] || { print -u2 "先运行 plugin/build.sh"; exit 2; }
[[ -d "$DEST" ]] || { print -u2 "找不到 ATAS X 指标目录: $DEST"; exit 3; }
cp "$SRC" "$DEST/.CR.OptionKeyLevels.dll.tmp"
mv "$DEST/.CR.OptionKeyLevels.dll.tmp" "$DEST/CR.OptionKeyLevels.dll"
print "已安装 $(shasum -a 256 "$DEST/CR.OptionKeyLevels.dll" | cut -c1-16)…  在 ATAS X: 指标 → Custom → CR option key levels"
