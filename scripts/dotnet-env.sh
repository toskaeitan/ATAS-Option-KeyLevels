#!/bin/bash
# Source from another Bash script after setting ROOT to the project root.
if [ -n "${ATAS_DOTNET:-}" ]; then
  DOTNET="$ATAS_DOTNET"
elif [ -n "${TT_DOTNET_TOOLCHAIN:-}" ]; then
  DOTNET="$TT_DOTNET_TOOLCHAIN/dotnet/dotnet"
elif command -v dotnet >/dev/null 2>&1; then
  DOTNET="$(command -v dotnet)"
else
  DOTNET="$HOME/.local/share/atas-gex-build/toolchain/dotnet/dotnet"
fi
[ -x "$DOTNET" ] || { echo "Set ATAS_DOTNET to an installed .NET 10.0.100 dotnet executable" >&2; exit 2; }
export DOTNET_ROOT="$(cd "$(dirname "$DOTNET")" && pwd)"
export DOTNET_CLI_HOME="$ROOT/.build/dotnet-home" NUGET_PACKAGES="$ROOT/.build/nuget-packages"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
