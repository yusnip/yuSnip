#!/usr/bin/env bash
# Build yuSnip for macOS as TWO self-contained .app bundles (no universal binary):
#   dist/macos/arm64/yuSnip.app  Apple Silicon (arm64)
#   dist/macos/x64/yuSnip.app    Intel (x86_64)
# The .app name is always yuSnip; architecture/version differentiate release archives
# (e.g. yuSnip-<version>-macos-arm64.aar / yuSnip-<version>-macos-x64.aar).
# Each bundle targets macOS 11+ and contains only its own architecture.
# Usage: ./tools/build-macos.sh [--release|--debug] [--notarize]
#   --release (default)  Release build; --debug builds Debug.
#   --notarize           After building, run tools/sign-notarize-macos.sh for both apps
#                        (codesign Developer ID + notarytool + staple + spctl + archives).
# Without --notarize, the bundles are still signed locally with the Developer ID
# identity when available (no notarization/staple), so rebuilds keep the same
# designated requirement and macOS TCC permissions survive. Set SIGN_IDENTITY
# to override, or LOCAL_SIGN=0 to skip local signing.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
SRC="$ROOT/src"
NATIVE="$SRC/native/macos"
DIST="$ROOT/dist/macos"
APP_ARM="$DIST/arm64/yuSnip.app"
APP_X64="$DIST/x64/yuSnip.app"
CONFIG=Release
NOTARIZE=0
for arg in "$@"; do
  case "$arg" in
    --release) CONFIG=Release ;;
    --debug) CONFIG=Debug ;;
    --notarize) NOTARIZE=1 ;;
    *) echo "unknown argument: $arg" >&2; exit 2 ;;
  esac
done

# Prefer the SDK matching src/global.json when installed under ~/.dotnet.
if [ -x "$HOME/.dotnet/dotnet" ]; then export PATH="$HOME/.dotnet:$PATH"; fi
DOTNET="${DOTNET:-dotnet}"
MIN_MACOS=11.0

echo "[1/7] Building native bridge libYuSnipMac.dylib (thin arm64 / x86_64 + repo universal for dev)..."
BASE_FLAGS="-O2 -fPIC -shared -fobjc-arc -std=gnu11 -Wno-unused-function -Wno-unguarded-availability-new -mmacosx-version-min=$MIN_MACOS -install_name @loader_path/libYuSnipMac.dylib -weak_framework ScreenCaptureKit -framework AppKit -framework CoreGraphics -framework Carbon -framework CoreMedia -framework CoreVideo -framework ApplicationServices -framework AVFoundation"
# shellcheck disable=SC2086
clang $BASE_FLAGS -arch arm64  -o "$NATIVE/.libYuSnipMac_arm64.dylib"  "$NATIVE/YuSnipMac.m"
# shellcheck disable=SC2086
clang $BASE_FLAGS -arch x86_64 -o "$NATIVE/.libYuSnipMac_x86_64.dylib" "$NATIVE/YuSnipMac.m"
lipo -create "$NATIVE/.libYuSnipMac_arm64.dylib" "$NATIVE/.libYuSnipMac_x86_64.dylib" \
  -output "$NATIVE/libYuSnipMac.dylib"

echo "[2/7] Updating app icon (AppIcon.ico -> AppIcon.icns)..."
if [ ! -f "$SRC/ScreenCaptureTool.Mac/Assets/AppIcon.icns" ]; then
  python3 "$ROOT/tools/make-macos-icon.py"
fi

echo "[3/7] Publishing yuSnip ($CONFIG, net8.0, self-contained, separate arm64 + x64 bundles)..."
# Remove stale outputs from older layouts so only the two arch trees remain.
rm -rf "$APP_ARM" "$APP_X64" "$DIST/yuSnip.app" "$DIST/yuSnip.zip" \
       "$DIST/yuSnip-arm64.app" "$DIST/yuSnip-x64.app"
mkdir -p "$APP_ARM/Contents/MacOS" "$APP_ARM/Contents/Resources" \
         "$APP_X64/Contents/MacOS" "$APP_X64/Contents/Resources"
"$DOTNET" publish "$SRC/ScreenCaptureTool.Mac/ScreenCaptureTool.Mac.csproj" \
  -c "$CONFIG" -r osx-arm64 --self-contained true \
  -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false \
  -o "$APP_ARM/Contents/MacOS" --nologo
"$DOTNET" publish "$SRC/ScreenCaptureTool.Mac/ScreenCaptureTool.Mac.csproj" \
  -c "$CONFIG" -r osx-x64 --self-contained true \
  -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false \
  -o "$APP_X64/Contents/MacOS" --nologo
# Keep each app strictly single-architecture: replace the universal dev dylib with its thin slice.
cp "$NATIVE/.libYuSnipMac_arm64.dylib"  "$APP_ARM/Contents/MacOS/libYuSnipMac.dylib"
cp "$NATIVE/.libYuSnipMac_x86_64.dylib" "$APP_X64/Contents/MacOS/libYuSnipMac.dylib"
rm -f "$NATIVE/.libYuSnipMac_arm64.dylib" "$NATIVE/.libYuSnipMac_x86_64.dylib"

echo "[4/7] Copying bundle metadata + icon..."
for spec in "$APP_ARM" "$APP_X64"; do
  cp "$SRC/ScreenCaptureTool.Mac/Info.plist" "$spec/Contents/Info.plist"
  cp "$SRC/ScreenCaptureTool.Mac/Assets/AppIcon.icns" "$spec/Contents/Resources/AppIcon.icns"
  cp "$SRC/ScreenCaptureTool/Assets/Black.ico" "$spec/Contents/Resources/AppIcon.ico"
  # Codesign requires Contents/MacOS to contain only Mach-O code; move non-code assets to Resources.
  if [ -f "$spec/Contents/MacOS/tray_icon.png" ]; then
    mv "$spec/Contents/MacOS/tray_icon.png" "$spec/Contents/Resources/tray_icon.png"
  fi
  printf 'APPL????' > "$spec/Contents/PkgInfo"
done

echo "[5/7] Bundling libgdiplus per architecture (optional; system/brew fallback)..."
bundle_gdi() {
  local arch="$1" out="$2"
  local src=""
  if [ "$arch" = "x64" ]; then
    [ -f /usr/local/lib/libgdiplus.dylib ] && src=/usr/local/lib/libgdiplus.dylib
  else
    [ -f /opt/homebrew/lib/libgdiplus.dylib ] && src=/opt/homebrew/lib/libgdiplus.dylib
  fi
  if [ -z "$src" ]; then
    echo "    $arch libgdiplus not found (install mono-libgdiplus); UI still opens"
    return
  fi
  cp -L "$src" "$out/libgdiplus.dylib"
  chmod u+w "$out/libgdiplus.dylib"
  mkdir -p "$out/lib"
  local seen; seen=$(mktemp)
  collect_gdi() {
    local file="$1"
    otool -L "$file" | awk 'NR>1 {print $1}' | while IFS= read -r dep; do
      local abs=""
      case "$dep" in
        /opt/*|/usr/local/*) abs="$dep" ;;
        @rpath/*)
          local rn="${dep#@rpath/}"
          if [ -f "/opt/homebrew/lib/$rn" ]; then abs="/opt/homebrew/lib/$rn"
          elif [ -f "/usr/local/lib/$rn" ]; then abs="/usr/local/lib/$rn"
          fi
          ;;
      esac
      if [ -n "$abs" ]; then
        local name; name=$(basename "$abs")
        if ! grep -qxF "$name" "$seen"; then
          echo "$name" >> "$seen"
          if [ -f "$abs" ]; then
            cp -L "$abs" "$out/lib/$name" 2>/dev/null || true
            chmod u+w "$out/lib/$name" 2>/dev/null || true
            collect_gdi "$out/lib/$name"
          fi
        fi
      fi
    done
  }
  collect_gdi "$out/libgdiplus.dylib"
  # Rewrite install names so the bundled libraries are relocatable without Homebrew paths.
  install_name_tool -id "@loader_path/libgdiplus.dylib" "$out/libgdiplus.dylib" 2>/dev/null || true
  otool -L "$out/libgdiplus.dylib" | awk 'NR>1 {print $1}' | while IFS= read -r dep; do
    local name=""
    case "$dep" in
      /opt/*|/usr/local/*) name=$(basename "$dep") ;;
      @rpath/*) name="${dep#@rpath/}" ;;
    esac
    if [ -n "$name" ] && [ -f "$out/lib/$name" ]; then
      install_name_tool -change "$dep" "@loader_path/lib/$name" "$out/libgdiplus.dylib" 2>/dev/null || true
    fi
  done
  for lib in "$out/lib"/*.dylib; do
    [ -f "$lib" ] || continue
    local name; name=$(basename "$lib")
    install_name_tool -id "@loader_path/$name" "$lib" 2>/dev/null || true
    otool -L "$lib" | awk 'NR>1 {print $1}' | while IFS= read -r dep; do
      local dn=""
      case "$dep" in
        /opt/*|/usr/local/*) dn=$(basename "$dep") ;;
        @rpath/*) dn="${dep#@rpath/}" ;;
      esac
      if [ -n "$dn" ] && [ -f "$out/lib/$dn" ]; then
        install_name_tool -change "$dep" "@loader_path/$dn" "$lib" 2>/dev/null || true
      fi
    done
  done
  # Homebrew bottles are built with the host macOS deployment target (e.g. minos 14.0)
  # even though these portable C libraries do not require newer APIs. Lower minos to
  # the bundle's declared minimum so they load on macOS 11 Big Sur.
  for gdi_lib in "$out/libgdiplus.dylib" "$out"/lib/*.dylib; do
    [ -f "$gdi_lib" ] || continue
    local tmp_lib; tmp_lib=$(mktemp "${TMPDIR:-/tmp}/yusnip-minos.XXXXXX")
    if xcrun vtool -set-build-version macos "$MIN_MACOS" 15.0 -replace -output "$tmp_lib" "$gdi_lib" >/dev/null 2>&1; then
      chmod u+w "$tmp_lib" 2>/dev/null || true
      mv -f "$tmp_lib" "$gdi_lib"
    else
      rm -f "$tmp_lib"
      echo "    WARN: failed to normalize minos for $gdi_lib" >&2
    fi
  done
  rm -f "$seen"
  echo "    $arch libgdiplus <- $src (+$(ls "$out/lib" | wc -l | tr -d ' ') dylibs)"
}
bundle_gdi arm64 "$APP_ARM/Contents/MacOS"
bundle_gdi x64   "$APP_X64/Contents/MacOS"
# Microsoft's ONNX Runtime NuGet binary carries minos 13.3; lower the load command to
# the bundle's declared minimum (portable CPU code paths, no macOS 13-only UI/API).
for app in "$APP_ARM" "$APP_X64"; do
  f="$app/Contents/MacOS/libonnxruntime.dylib"
  [ -f "$f" ] || continue
  tmp_lib=$(mktemp "${TMPDIR:-/tmp}/yusnip-onnx-minos.XXXXXX")
  if xcrun vtool -set-build-version macos "$MIN_MACOS" 15.0 -replace -output "$tmp_lib" "$f" >/dev/null 2>&1; then
    chmod u+w "$tmp_lib" 2>/dev/null || true
    mv -f "$tmp_lib" "$f"
  else
    rm -f "$tmp_lib"
    echo "    WARN: failed to normalize minos for $f" >&2
  fi
done

echo "[6/7] Verifying bundle layouts..."
for spec in "$APP_ARM:arm64" "$APP_X64:x86_64"; do
  app="${spec%%:*}"
  want="${spec##*:}"
  got=$(lipo -archs "$app/Contents/MacOS/yuSnip")
  if [ "$got" != "$want" ]; then
    echo "unexpected executable architecture for $app: $got (want $want)" >&2
    exit 1
  fi
  if [ ! -f "$app/Contents/Resources/AppIcon.icns" ] || [ ! -f "$app/Contents/Info.plist" ]; then
    echo "missing bundle metadata in $app" >&2
    exit 1
  fi
  # Contents/MacOS 只允许已签名的 Mach-O（codesign 会把非 Mach-O 当子组件报错）。
  while IFS= read -r -d '' f; do
    if ! file -b "$f" | grep -q "Mach-O"; then
      echo "non-Mach-O file in Contents/MacOS: $f" >&2
      exit 1
    fi
  done < <(find "$app/Contents/MacOS" -type f -print0)
  echo "    $app -> $got"
done

echo "[7/8] Signing bundles locally with Developer ID (no notarization)..."
LOCAL_SIGN="${LOCAL_SIGN:-1}"
SIGN_IDENTITY="${SIGN_IDENTITY:-Developer ID Application: Darcy xg (GM63B4YUA7)}"
ENT="$SRC/ScreenCaptureTool.Mac/yuSnip.entitlements"
if [ "$NOTARIZE" = "0" ] && [ "$LOCAL_SIGN" = "1" ]; then
  IDENTITIES_TMP=$(mktemp "${TMPDIR:-/tmp}/yusnip-local-identities.XXXXXX")
  if security find-identity -v -p codesigning > "$IDENTITIES_TMP" 2>/dev/null \
      && grep -Fq "$SIGN_IDENTITY" "$IDENTITIES_TMP"; then
    for app in "$APP_ARM" "$APP_X64"; do
      # Sign nested Mach-O payloads first, then the bundle itself so Info.plist
      # (top.yusnip.yuSnip) is bound and the designated requirement stays stable.
      find "$app/Contents" -type f -print0 | while IFS= read -r -d '' f; do
        if file -b "$f" | grep -q "Mach-O"; then
          if [ "$f" = "$app/Contents/MacOS/yuSnip" ]; then continue; fi
          codesign --force --options runtime --timestamp=none --sign "$SIGN_IDENTITY" "$f" >/dev/null 2>&1
        fi
      done
      codesign --force --options runtime --timestamp=none --entitlements "$ENT" --sign "$SIGN_IDENTITY" "$app"
      codesign --verify --deep --strict --verbose=2 "$app" 2>&1 | tail -1
    done
    echo "    local signed (no notarization): $SIGN_IDENTITY"
  else
    echo "    WARN: signing identity not found; leaving bundles ad-hoc (TCC may re-prompt after rebuilds)" >&2
    echo "    identity: $SIGN_IDENTITY (set SIGN_IDENTITY or LOCAL_SIGN=0 to adjust)" >&2
  fi
  rm -f "$IDENTITIES_TMP"
elif [ "$NOTARIZE" = "1" ]; then
  echo "    skipped: --notarize runs the release signing/notarization flow below"
fi

echo "[8/8] Done: $APP_ARM and $APP_X64"
if [ "$NOTARIZE" = "1" ]; then
  bash "$ROOT/tools/sign-notarize-macos.sh"
fi
echo "Run (Apple Silicon): open $APP_ARM"
echo "Run (Intel):         open $APP_X64"
echo "Release archives:    dist/macos/yuSnip-<version>-macos-arm64.aar and yuSnip-<version>-macos-x64.aar (after --notarize)"
