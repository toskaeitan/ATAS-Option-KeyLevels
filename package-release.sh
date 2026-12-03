#!/bin/bash
# Builds the indicator and writes release/CR-OptionKeyLevels-{ATASX-macOS,ATAS-Windows}-v<version>.zip
# (DLL, installer, user guide, checksums). The engine and the licence tool are not part of the package.
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$HERE/plugin/CR.OptionKeyLevels.csproj")"
"$HERE/plugin/build.sh"
mkdir -p "$HERE/release"
# The same DLL runs in ATAS X (macOS) and ATAS (Windows); only the installer differs.
for target in "ATASX-macOS:install.command" "ATAS-Windows:install.bat"; do
  NAME="CR-OptionKeyLevels-${target%%:*}-v$VERSION"
  INSTALLER="${target##*:}"
  OUT="$HERE/release/$NAME"
  rm -rf "$OUT" "$OUT.zip"
  mkdir -p "$OUT"
  cp "$HERE/plugin/out/CR.OptionKeyLevels.dll" "$HERE/release-files/$INSTALLER" "$HERE/release-files/README.zh-CN.md" "$OUT/"
  [ "$INSTALLER" = install.command ] && chmod +x "$OUT/install.command"
  (cd "$OUT" && shasum -a 256 CR.OptionKeyLevels.dll "$INSTALLER" README.zh-CN.md > SHA256SUMS)
  (cd "$HERE/release" && zip -q -r -X "$NAME.zip" "$NAME")
  shasum -a 256 "$OUT.zip"
done
