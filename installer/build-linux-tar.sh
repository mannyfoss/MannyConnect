#!/usr/bin/env bash
# Builds installer/out/MannyConnect-<version>-linux-<arch>.tar.gz: a self-contained MannyConnect for Linux, with the
# built-in RDP client (mannyconnect-rdp) and its licences next to it.
# Usage: installer/build-linux-tar.sh [linux-x64|linux-arm64]   (default linux-x64)
# Works on macOS or Linux. The RDP client must already be in native/out/<rid>/: build it on Linux with
# native/build.sh, or download it from the "Built-in RDP helper" GitHub workflow (see native/README.md).
# MANNYCONNECT_NO_RDP_HELPER=1 builds the package without it (RDP then needs xfreerdp, as in 0.5.x).
set -euo pipefail
cd "$(dirname "$0")/.."
export AVALONIA_TELEMETRY_OPTOUT=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
RID="${1:-linux-x64}"
ARCH="${RID#linux-}"
VERSION=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' src/MannyConnect.App/MannyConnect.App.csproj)
HELPER="native/out/$RID/mannyconnect-rdp"
if [[ "${MANNYCONNECT_NO_RDP_HELPER:-}" != 1 ]]; then
  if [[ ! -f "$HELPER" ]]; then
    echo "The built-in RDP client for $RID is missing ($HELPER)." >&2
    echo "Build it on Linux with native/build.sh $RID, or download it from the \"Built-in RDP helper\" workflow." >&2
    echo "To build without it, set MANNYCONNECT_NO_RDP_HELPER=1." >&2
    exit 1
  fi
  chmod +x "$HELPER"
fi

OUT=$(mktemp -d)
DIR="$OUT/MannyConnect-$VERSION"
dotnet publish src/MannyConnect.App -c Release -f net10.0 -r "$RID" --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true \
  -o "$DIR"
rm -f "$DIR/"*.pdb
cp src/MannyConnect.App/Assets/MannyConnect.png README.md LICENSE SECURITY-AND-PRIVACY.md "$DIR/"
chmod 755 "$DIR/MannyConnect"
if [[ "${MANNYCONNECT_NO_RDP_HELPER:-}" != 1 ]]; then
  [[ -x "$DIR/mannyconnect-rdp" ]] || { echo "mannyconnect-rdp didn't end up in the package" >&2; exit 1; }
  chmod 755 "$DIR/mannyconnect-rdp"
fi

mkdir -p installer/out
# No macOS metadata (._ files, extended attributes) in a Linux archive.
export COPYFILE_DISABLE=1
TAR_OPTS=()
if tar --version 2>/dev/null | grep -q bsdtar; then TAR_OPTS+=(--no-mac-metadata --no-xattrs); else TAR_OPTS+=(--owner=0 --group=0); fi
tar "${TAR_OPTS[@]}" --uid 0 --gid 0 -C "$OUT" -czf "installer/out/MannyConnect-$VERSION-linux-$ARCH.tar.gz" "MannyConnect-$VERSION" 2>/dev/null ||
  tar "${TAR_OPTS[@]}" -C "$OUT" -czf "installer/out/MannyConnect-$VERSION-linux-$ARCH.tar.gz" "MannyConnect-$VERSION"
rm -rf "$OUT"
echo "Built installer/out/MannyConnect-$VERSION-linux-$ARCH.tar.gz"
