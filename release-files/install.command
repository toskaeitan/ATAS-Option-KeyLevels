#!/bin/zsh
# Installs "CR option key levels" into ATAS X (macOS). ATAS X watches the folder and hot-loads the indicator.
set -eu
ROOT="${0:A:h}"
DEST="$HOME/Library/Application Support/ATAS/Indicators"
[[ -f "$ROOT/CR.OptionKeyLevels.dll" ]] || { print -u2 "[错误] 找不到 CR.OptionKeyLevels.dll"; exit 2; }
[[ -d "/Applications/ATAS X.app" ]] || { print -u2 "[错误] 未找到 /Applications/ATAS X.app"; exit 3; }
(cd "$ROOT" && shasum -a 256 -c SHA256SUMS >/dev/null) || { print -u2 "[错误] 文件校验失败，请重新下载"; exit 4; }
mkdir -p "$DEST"
cp "$ROOT/CR.OptionKeyLevels.dll" "$DEST/.CR.OptionKeyLevels.dll.tmp"
xattr -d com.apple.quarantine "$DEST/.CR.OptionKeyLevels.dll.tmp" 2>/dev/null || true
mv "$DEST/.CR.OptionKeyLevels.dll.tmp" "$DEST/CR.OptionKeyLevels.dll"
print "[完成] 已安装。在 ATAS X：Indicators → Custom → CR option key levels"
print "       然后在指标设置的 “License（许可）” 中粘贴你的许可。"
