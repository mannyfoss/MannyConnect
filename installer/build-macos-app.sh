#!/usr/bin/env bash
# Builds installer/out/MannyConnect-<version>-macos-<arch>.tar.gz containing MannyConnect.app.
# Usage: installer/build-macos-app.sh [osx-arm64|osx-x64]   (default osx-arm64, i.e. Apple Silicon)
# Works on macOS or Linux. The app is ad-hoc signed by the .NET SDK, not notarised: on first launch use
# right-click > Open (or System Settings > Privacy & Security > Open Anyway).
#
# The built-in RDP client (mannyconnect-rdp) is part of the app. On a Mac this script builds it first with
# native/build.sh (needs Xcode's command-line tools and `brew install cmake ninja pkg-config`; the first build
# takes a while, later ones only rebuild what changed). On Linux it can't be built for macOS, so download it from
# the "Built-in RDP helper" GitHub workflow into native/out/<rid>/ first (see native/README.md).
# MANNYCONNECT_NO_RDP_HELPER=1 builds the app without it (RDP tabs then use Windows App, as in 0.5.x).
set -euo pipefail
cd "$(dirname "$0")/.."
export AVALONIA_TELEMETRY_OPTOUT=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
RID="${1:-osx-arm64}"
ARCH="${RID#osx-}"
VERSION=$(grep -oP '(?<=<Version>)[^<]+' src/MannyConnect.App/MannyConnect.App.csproj 2>/dev/null || sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' src/MannyConnect.App/MannyConnect.App.csproj)
HELPER="native/out/$RID/mannyconnect-rdp"
if [[ "${MANNYCONNECT_NO_RDP_HELPER:-}" != 1 ]]; then
  if [[ "$(uname -s)" == Darwin ]]; then
    missing=()
    for tool in cc cmake ninja pkg-config perl git; do command -v "$tool" >/dev/null || missing+=("$tool"); done
    if (( ${#missing[@]} )); then
      echo "Building the built-in RDP client needs: ${missing[*]}" >&2
      echo "Install them with: xcode-select --install; brew install cmake ninja pkg-config" >&2
      exit 1
    fi
    bash native/build.sh "$RID"
  elif [[ ! -f "$HELPER" ]]; then
    echo "The built-in RDP client for $RID is missing ($HELPER)." >&2
    echo "Build on a Mac, or download it from the \"Built-in RDP helper\" workflow (see native/README.md)." >&2
    echo "To build without it, set MANNYCONNECT_NO_RDP_HELPER=1." >&2
    exit 1
  fi
  chmod +x "$HELPER"
fi
OUT=$(mktemp -d)
APP="$OUT/MannyConnect.app"
dotnet publish src/MannyConnect.App -c Release -f net10.0 -r "$RID" --self-contained true -o "$APP/Contents/MacOS"
rm -f "$APP/Contents/MacOS/"*.pdb
if [[ "${MANNYCONNECT_NO_RDP_HELPER:-}" != 1 && ! -x "$APP/Contents/MacOS/mannyconnect-rdp" ]]; then
  echo "mannyconnect-rdp didn't end up in the app bundle" >&2; exit 1
fi
mkdir -p "$APP/Contents/Resources"
cp src/MannyConnect.App/Assets/MannyConnect.icns "$APP/Contents/Resources/"
cat > "$APP/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>MannyConnect</string>
  <key>CFBundleDisplayName</key><string>MannyConnect</string>
  <key>CFBundleIdentifier</key><string>com.mannyconnect.app</string>
  <key>CFBundleExecutable</key><string>MannyConnect</string>
  <key>CFBundleIconFile</key><string>MannyConnect.icns</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleVersion</key><string>$VERSION</string>
  <key>CFBundleShortVersionString</key><string>$VERSION</string>
  <key>LSMinimumSystemVersion</key><string>12.0</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSLocalNetworkUsageDescription</key><string>MannyConnect connects to the servers, switches and other devices in your connection list, many of which are on your local network.</string>
  <key>LSApplicationCategoryType</key><string>public.app-category.utilities</string>
  <key>NSHumanReadableCopyright</key><string>GPL v2. Based on mRemoteNG.</string>
</dict>
</plist>
PLIST
[[ -f "$APP/Contents/MacOS/mannyconnect-rdp" ]] || echo "Note: no built-in RDP client (run native/build.sh $RID first); RDP will use Windows App." >&2
# On a Mac, re-sign the whole bundle ad hoc so macOS sees one consistent signature. Extended attributes (quarantine,
# Finder info) must go first: codesign refuses them, and a bundle whose files don't match its seal is "damaged".
if command -v codesign >/dev/null; then
  xattr -cr "$APP" 2>/dev/null || true
  codesign --force --deep -s - "$APP"
  codesign --verify --deep --strict "$APP" || { echo "The app's signature is invalid; not packaging it." >&2; exit 1; }
fi
mkdir -p installer/out
tar -C "$OUT" -czf "installer/out/MannyConnect-$VERSION-macos-$ARCH.tar.gz" MannyConnect.app
rm -rf "$OUT"
echo "Built installer/out/MannyConnect-$VERSION-macos-$ARCH.tar.gz"
