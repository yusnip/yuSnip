#!/usr/bin/env bash
# Sign, notarize and staple the two architecture-specific yuSnip .app bundles:
#   dist/macos/arm64/yuSnip.app  and  dist/macos/x64/yuSnip.app
# Uses the Developer ID Application certificate in the login keychain and the
# notarytool keychain profile.
# After stapling, creates release archives named yuSnip-<version>-macos-arm64.<ext>
# and yuSnip-<version>-macos-x64.<ext> (default ext is aar = Apple Archive lzma, like Quicker CE;
# override with ARCHIVE_EXT=zip to fall back to ditto zip).
# Env overrides: SIGN_IDENTITY, NOTARY_PROFILE, APP_PATH (sign only this app).
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
ENT="$ROOT/src/ScreenCaptureTool.Mac/yuSnip.entitlements"
IDENTITY="${SIGN_IDENTITY:-Developer ID Application: Darcy xg (GM63B4YUA7)}"
PROFILE="${NOTARY_PROFILE:-notaryprofile}"
ARCHIVE_EXT="${ARCHIVE_EXT:-aar}"
if [ -n "${APP_PATH:-}" ]; then
  APPS=("$APP_PATH")
else
  APPS=("$ROOT/dist/macos/arm64/yuSnip.app" "$ROOT/dist/macos/x64/yuSnip.app")
fi

IDENTITIES_TMP="$(mktemp "${TMPDIR:-/tmp}/yusnip-sign-identities.XXXXXX")"
trap 'rm -f "$IDENTITIES_TMP"' EXIT
if ! security find-identity -v -p codesigning > "$IDENTITIES_TMP"; then
  echo "failed to query code-signing identities" >&2; exit 1
fi
if ! grep -Fq "$IDENTITY" "$IDENTITIES_TMP"; then
  echo "signing identity not found in keychain: $IDENTITY" >&2
  exit 1
fi

for APP in "${APPS[@]}"; do
  NAME="$(basename "$APP")"
  ARCH="$(basename "$(dirname "$APP")")"
  if [ ! -d "$APP" ]; then echo "app not found: $APP" >&2; exit 1; fi
  ZIP="/tmp/notarize-yuSnip-$ARCH-$NAME.zip"
  LOG="/tmp/yusnip-notary-$ARCH-$NAME.log"

  echo "===== $ARCH/$NAME ====="
  echo "[1/5] Signing nested Mach-O binaries (hardened runtime + secure timestamp)..."
  # Sign every Mach-O inside the payload, deepest paths first. The main executable
  # (Contents/MacOS/yuSnip) is signed together with the bundle below so it gets the
  # bundle identifier top.yusnip.yuSnip and the app entitlements.
  find "$APP/Contents" -type f -print0 | while IFS= read -r -d '' f; do
    if file -b "$f" | grep -q "Mach-O"; then
      if [ "$f" = "$APP/Contents/MacOS/yuSnip" ]; then continue; fi
      codesign --force --options runtime --timestamp --sign "$IDENTITY" "$f"
    fi
  done

  echo "[2/5] Signing app bundle (entitlements + identifier)..."
  codesign --force --options runtime --timestamp --entitlements "$ENT" --sign "$IDENTITY" "$APP"

  echo "[3/5] Verifying signature..."
  codesign --verify --deep --strict --verbose=2 "$APP"
  SIG_INFO=$(codesign -dvv "$APP" 2>&1 || true)
  if ! grep -q "Timestamp=" <<<"$SIG_INFO"; then
    echo "missing secure timestamp in $NAME (notarization would fail)" >&2
    exit 1
  fi
  REQ_INFO=$(codesign -d -r- "$APP" 2>&1 || true)
  if ! grep -q 'identifier "top.yusnip.yuSnip"' <<<"$REQ_INFO"; then
    echo "unexpected designated requirement for $NAME:" >&2
    echo "$REQ_INFO" >&2
    exit 1
  fi

  echo "[4/5] Submitting $NAME to Apple notary service (profile: $PROFILE)..."
  rm -f "$ZIP"
  /usr/bin/ditto -c -k --keepParent "$APP" "$ZIP"
  xcrun notarytool submit "$ZIP" --keychain-profile "$PROFILE" --wait --output-format normal | tee "$LOG"
  if ! grep -q "status: Accepted" "$LOG"; then
    echo "notarization was not accepted for $NAME; see $LOG" >&2
    exit 1
  fi

  echo "[5/5] Stapling ticket and validating Gatekeeper assessment..."
  xcrun stapler staple "$APP"
  xcrun stapler validate "$APP"
  spctl --assess --type exec --verbose=4 "$APP"
  rm -f "$ZIP"
  VERSION=$(/usr/libexec/PlistBuddy -c "Print :CFBundleShortVersionString" "$APP/Contents/Info.plist")
  FINAL_ARCHIVE="$ROOT/dist/macos/yuSnip-$VERSION-macos-$ARCH.$ARCHIVE_EXT"
  rm -f "$FINAL_ARCHIVE"
  if [ "$ARCHIVE_EXT" = "aar" ]; then
    # Apple Archive (-a lzma -b 8m) beats zip/dmg size on macOS 11+ and extracts
    # natively by double-clicking (Archive Utility); preserves symlinks + xattrs
    # including the notarization ticket. Same recipe as QuickerCommunityEdition.
    /usr/bin/aa archive -D "$APP" -o "$FINAL_ARCHIVE" -a lzma -b 8m
    if [ ! -f "$FINAL_ARCHIVE" ]; then
      echo "apple archive was not created: $FINAL_ARCHIVE" >&2
      exit 1
    fi
  else
    /usr/bin/ditto -c -k --keepParent "$APP" "$FINAL_ARCHIVE"
  fi
  echo "Signed + notarized + stapled: $APP"
  echo "Release archive: $FINAL_ARCHIVE"
done
