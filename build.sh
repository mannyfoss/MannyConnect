#!/usr/bin/env bash
# Builds self-contained MannyConnect packages into ./publish/<runtime>/
# Usage: ./build.sh            (this machine's platform)
#        ./build.sh --all      (Windows, Linux and macOS)
set -euo pipefail
cd "$(dirname "$0")"
export AVALONIA_TELEMETRY_OPTOUT=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
case "$(uname -s)-$(uname -m)" in
  Linux-x86_64) rids=(linux-x64) ;;
  Linux-aarch64) rids=(linux-arm64) ;;
  Darwin-arm64) rids=(osx-arm64) ;;
  Darwin-*) rids=(osx-x64) ;;
  *) rids=(win-x64) ;;
esac
[[ "${1:-}" == "--all" ]] && rids=(win-x64 win-arm64 linux-x64 linux-arm64 osx-x64 osx-arm64)
dotnet test tests/MannyConnect.Tests
for rid in "${rids[@]}"; do
  tfm=net10.0; [[ "$rid" == win-* ]] && tfm=net10.0-windows
  dotnet publish src/MannyConnect.App -c Release -f "$tfm" -r "$rid" --self-contained true \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
    -p:EnableCompressionInSingleFile=true -o "publish/$rid"
done
echo "Done. Output is in ./publish"
