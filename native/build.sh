#!/usr/bin/env bash
# Builds MannyConnect's built-in RDP client (mannyconnect-rdp) for one platform into native/out/<rid>/,
# where the app build (build.sh, installer/build-macos-app.sh) picks it up.
#
# Usage: native/build.sh linux-x64|linux-arm64|osx-arm64|osx-x64
#
# OpenSSL and FreeRDP are built from source as static libraries and linked into the helper, so it needs nothing
# else installed: on Linux it depends only on glibc and zlib, on macOS only on system frameworks.
# Build Linux helpers on the oldest distribution you support (the GitHub workflow uses Ubuntu 22.04, glibc 2.35).
#
# Needs: a C compiler, cmake, ninja, perl, git, pkg-config, zlib headers (Linux: zlib1g-dev).
set -euo pipefail

RID="${1:?usage: native/build.sh <linux-x64|linux-arm64|osx-arm64|osx-x64>}"
FREERDP_VERSION="${FREERDP_VERSION:-3.33.1}"
OPENSSL_VERSION="${OPENSSL_VERSION:-3.5.9}"
# The exact commits of those tags, so a moved tag can't change what's built. To update: change the version, then take
# the commit from  git ls-remote <url> 'refs/tags/<tag>^{}'
FREERDP_COMMIT="${FREERDP_COMMIT:-65bcca1913a28cbdd7eb913599f692bd2b707991}"
OPENSSL_COMMIT="${OPENSSL_COMMIT:-45e844fa2a14ec92d146bd8f5778ac130b6625fb}"

ROOT=$(cd "$(dirname "$0")" && pwd)
WORK="$ROOT/work/$RID"
# One prefix per version pair, so changing either version rebuilds from clean sources.
PREFIX="$WORK/prefix-openssl$OPENSSL_VERSION-freerdp$FREERDP_VERSION"
OSSL_SRC="$WORK/openssl-$OPENSSL_VERSION"
RDP_SRC="$WORK/FreeRDP-$FREERDP_VERSION"
OUT="$ROOT/out/$RID"
JOBS=$(getconf _NPROCESSORS_ONLN 2>/dev/null || sysctl -n hw.ncpu 2>/dev/null || echo 4)
CMAKE_EXTRA=()

case "$RID" in
  linux-x64)   OPENSSL_TARGET=linux-x86_64 ;;
  linux-arm64) OPENSSL_TARGET=linux-aarch64 ;;
  osx-arm64)   OPENSSL_TARGET=darwin64-arm64-cc;  ARCH=arm64 ;;
  osx-x64)     OPENSSL_TARGET=darwin64-x86_64-cc; ARCH=x86_64 ;;
  *) echo "Unknown runtime: $RID" >&2; exit 1 ;;
esac
if [[ "$RID" == osx-* ]]; then
  export MACOSX_DEPLOYMENT_TARGET=12.0
  export CFLAGS="-arch $ARCH -mmacosx-version-min=12.0"
  CMAKE_EXTRA+=(-DCMAKE_OSX_ARCHITECTURES="$ARCH" -DCMAKE_OSX_DEPLOYMENT_TARGET=12.0)
fi

mkdir -p "$WORK" "$OUT/licenses"

fetch() { # fetch <folder> <git url> <tag> <commit>
  if [[ ! -d "$1" ]]; then
    git -c advice.detachedHead=false clone --depth 1 --branch "$3" "$2" "$1"
  fi
  local head
  head=$(git -C "$1" rev-parse HEAD)
  if [[ "$head" != "$4" ]]; then
    echo "$2 $3 is commit $head, not the expected $4. Not building it." >&2
    exit 1
  fi
}

echo "== OpenSSL $OPENSSL_VERSION ($OPENSSL_TARGET)"
fetch "$OSSL_SRC" https://github.com/openssl/openssl.git "openssl-$OPENSSL_VERSION" "$OPENSSL_COMMIT"
if [[ ! -f "$PREFIX/lib/libssl.a" ]]; then
  (cd "$OSSL_SRC" &&
    ./Configure "$OPENSSL_TARGET" no-shared no-tests no-docs no-apps no-module \
      --prefix="$PREFIX" --libdir=lib --openssldir=/etc/ssl &&
    make -j"$JOBS" build_libs &&
    make install_dev)
fi

echo "== FreeRDP $FREERDP_VERSION"
fetch "$RDP_SRC" https://github.com/FreeRDP/FreeRDP.git "$FREERDP_VERSION" "$FREERDP_COMMIT"
# Only what a headless client needs. Channels are built into the library; no X11, Wayland, SDL, audio
# back ends on Linux, printers (CUPS), smart cards (PC/SC), Kerberos, FFmpeg or Azure AD sign-in yet.
cmake -S "$RDP_SRC" -B "$WORK/freerdp-build-$FREERDP_VERSION" -G Ninja \
  -DCMAKE_BUILD_TYPE=Release -DCMAKE_INSTALL_PREFIX="$PREFIX" -DCMAKE_PREFIX_PATH="$PREFIX" \
  -DCMAKE_POSITION_INDEPENDENT_CODE=ON -DBUILD_SHARED_LIBS=OFF -DBUILD_TESTING=OFF \
  -DOPENSSL_ROOT_DIR="$PREFIX" -DOPENSSL_USE_STATIC_LIBS=ON \
  -DWITH_CLIENT=ON -DWITH_CLIENT_COMMON=ON -DWITH_CLIENT_CHANNELS=ON -DWITH_CHANNELS=ON -DBUILTIN_CHANNELS=ON \
  -DWITH_CLIENT_SDL=OFF -DWITH_CLIENT_SDL2=OFF -DWITH_CLIENT_SDL3=OFF -DWITH_CLIENT_MAC=OFF -DWITH_CLIENT_IOS=OFF \
  -DWITH_X11=OFF -DWITH_WAYLAND=OFF -DWITH_SERVER=OFF -DWITH_SHADOW=OFF -DWITH_PROXY=OFF -DWITH_SAMPLE=OFF \
  -DWITH_PLATFORM_SERVER=OFF -DWITH_WINPR_TOOLS=OFF -DWITH_MANPAGES=OFF \
  -DWITH_FFMPEG=OFF -DWITH_DSP_FFMPEG=OFF -DWITH_VIDEO_FFMPEG=OFF -DWITH_SWSCALE=OFF -DWITH_OPENH264=OFF \
  -DWITH_CUPS=OFF -DWITH_PCSC=OFF -DWITH_KRB5=OFF -DWITH_FUSE=OFF -DWITH_LIBSYSTEMD=OFF -DWITH_URIPARSER=OFF \
  -DWITH_PULSE=OFF -DWITH_ALSA=OFF -DWITH_OSS=OFF -DWITH_FAAD2=OFF -DWITH_FAAC=OFF -DWITH_SOXR=OFF \
  -DWITH_GSM=OFF -DWITH_LAME=OFF -DWITH_OPUS=OFF -DWITH_CAIRO=OFF -DWITH_WEBVIEW=OFF -DWITH_AAD=OFF \
  -DWITH_JSON_DISABLED=ON -DWITH_UNICODE_BUILTIN=ON -DWITH_KEYBOARD_LAYOUT_FROM_FILE=OFF \
  -DWITH_TIMEZONE_ICU=OFF -DCHANNEL_URBDRC=OFF \
  -DWITH_INTERNAL_RC4=ON -DWITH_INTERNAL_MD4=ON -DWITH_INTERNAL_MD5=ON \
  "${CMAKE_EXTRA[@]}"
cmake --build "$WORK/freerdp-build-$FREERDP_VERSION" -j "$JOBS"
cmake --install "$WORK/freerdp-build-$FREERDP_VERSION"

echo "== mannyconnect-rdp"
cmake -S "$ROOT/mannyconnect-rdp" -B "$WORK/helper-build-$FREERDP_VERSION" -G Ninja \
  -DCMAKE_BUILD_TYPE=Release -DCMAKE_PREFIX_PATH="$PREFIX" -DOPENSSL_ROOT_DIR="$PREFIX" -DOPENSSL_USE_STATIC_LIBS=ON \
  "${CMAKE_EXTRA[@]}"
cmake --build "$WORK/helper-build-$FREERDP_VERSION"

cp "$WORK/helper-build-$FREERDP_VERSION/mannyconnect-rdp" "$OUT/mannyconnect-rdp"
if [[ "$RID" == osx-* ]]; then strip -x "$OUT/mannyconnect-rdp"; else strip "$OUT/mannyconnect-rdp"; fi
chmod 755 "$OUT/mannyconnect-rdp"

cp "$ROOT/mannyconnect-rdp/LICENSE" "$OUT/licenses/mannyconnect-rdp-LICENSE.txt"
cp "$RDP_SRC/LICENSE" "$OUT/licenses/FreeRDP-LICENSE.txt"
cp "$OSSL_SRC/LICENSE.txt" "$OUT/licenses/OpenSSL-LICENSE.txt"
cat > "$OUT/licenses/README.txt" <<EOF
mannyconnect-rdp, MannyConnect's built-in RDP client for macOS and Linux, is a separate program from MannyConnect.
It is MIT licensed and contains FreeRDP $FREERDP_VERSION (Apache License 2.0, https://www.freerdp.com) and
OpenSSL $OPENSSL_VERSION (Apache License 2.0, https://www.openssl-library.org), built from their unmodified sources.
EOF

echo "Built $OUT/mannyconnect-rdp"
"$OUT/mannyconnect-rdp" --version || echo "(this machine can't run the $RID build, which is fine when cross-compiling)"
