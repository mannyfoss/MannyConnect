#!/usr/bin/env bash
# Builds installer/out/MannyConnect-<version>-x64.msi from a win-x64 publish, using wixl (msitools) on Linux.
# On Windows you can build the same MannyConnect.wxs with WiX 3: candle -dVersion=... -dSourceDir=... then light.
set -euo pipefail
cd "$(dirname "$0")/.."
export AVALONIA_TELEMETRY_OPTOUT=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
VERSION=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' src/MannyConnect.App/MannyConnect.App.csproj)
dotnet publish src/MannyConnect.App -c Release -f net10.0-windows -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true \
  -o publish/win-x64
STAGE=$(mktemp -d)
cp publish/win-x64/MannyConnect.exe "$STAGE/"
cp LICENSE "$STAGE/LICENSE.txt"
cp src/MannyConnect.App/Assets/MannyConnect.ico README.md SECURITY-AND-PRIVACY.md "$STAGE/"
mkdir -p installer/out
# Newer wixl (0.101+) refuses absolute source paths, so build from inside the staging folder.
OUTDIR="$PWD/installer/out"
cp installer/MannyConnect.wxs "$STAGE/"
(cd "$STAGE" && wixl -a x64 -D Version="$VERSION" -D SourceDir=. -o "$OUTDIR/MannyConnect-$VERSION-x64.msi" MannyConnect.wxs)
rm -rf "$STAGE"
echo "Built installer/out/MannyConnect-$VERSION-x64.msi"
