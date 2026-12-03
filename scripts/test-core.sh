#!/bin/bash
# ATAS-free C# logic suite; no NuGet download or application install.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"
source "$ROOT/scripts/dotnet-env.sh"
"$DOTNET" build plugin/tests/CR.OptionKeyLevels.Tests.csproj -c Release --nologo -v quiet \
  --configfile plugin/NuGet.Config -p:UseSharedCompilation=false
"$DOTNET" "$ROOT/plugin/tests/bin/Release/net10.0/CR.OptionKeyLevels.Tests.dll"
