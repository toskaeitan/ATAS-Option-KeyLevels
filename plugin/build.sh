#!/bin/bash
# Offline compilation against ATAS reference assemblies. Does not install or launch ATAS.
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(dirname "$HERE")"
cd "$ROOT"
source "$ROOT/scripts/dotnet-env.sh"
ATAS_BUNDLE="${ATAS_BUNDLE:-/Applications/ATAS X.app/Contents/MonoBundle}"
for reference in ATAS.Indicators OFT.Rendering System.Drawing.Common; do
  [ -f "$ATAS_BUNDLE/$reference.dll" ] || { echo "Missing ATAS reference: $ATAS_BUNDLE/$reference.dll" >&2; exit 3; }
done
echo "== dotnet $("$DOTNET" --version)"
"$DOTNET" build "$HERE/CR.OptionKeyLevels.csproj" -c Release --nologo -v quiet \
  --configfile "$HERE/NuGet.Config" -o "$HERE/out" -p:UseSharedCompilation=false -p:ATASBundle="$ATAS_BUNDLE"
shasum -a 256 "$HERE/out/CR.OptionKeyLevels.dll"
if [ "${1:-}" != "--no-tests" ]; then
  bash "$ROOT/scripts/test-core.sh"
fi
