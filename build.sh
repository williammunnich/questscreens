#!/bin/bash
# @file build.sh
# Builds, tests and runs this macOS app with the command-line Swift compiler (no Xcode project).
# @project Quest Screens
# @usage ./build.sh            build "Quest Screens.app" in this folder (signed for this Mac only)
#        ./build.sh test       compile and run the logic tests (Tests/main.swift)
#        ./build.sh selftest   build, then run the app's built-in check of its real controls
#        ./build.sh snapshot   build, then write the window as snapshot.png (to look at the UI)
#        ./build.sh run        build, then open the app
#        ./build.sh clean      delete everything this script creates
# @exit 0 ok; non-zero when a compile, test or check failed
# @author OpenCode (deepseek-v4.1-flash), made with Claude Code for the Quest Screens project
#         (stable signing added by Claude (Anthropic))
# @date Last edited 2026-11-27
set -euo pipefail
cd "$(dirname "$0")"

# Change these three for a new app. BUNDLE_ID must be unique per app (reverse-domain style).
APP_NAME="Quest Screens"
BUNDLE_ID="com.example.questscreens"
MIN_MACOS="14.0"  # 14+: AVCaptureDevice.DeviceType.external (USB cameras, CameraStream.swift)

APP="$APP_NAME.app"
BIN="$APP/Contents/MacOS/$APP_NAME"

# Compiles every Swift file in Sources/ into the app bundle and writes its Info.plist.
build() {
  mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
  # CGVirtualDisplay.h declares Apple's private virtual display classes (VirtualDisplay.swift).
  swiftc -O -target "$(uname -m)-apple-macos$MIN_MACOS" -import-objc-header Sources/CGVirtualDisplay.h -o "$BIN" Sources/*.swift
  cat > "$APP/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>CFBundleExecutable</key><string>$APP_NAME</string>
<key>CFBundleIdentifier</key><string>$BUNDLE_ID</string>
<key>CFBundleName</key><string>$APP_NAME</string>
<key>CFBundlePackageType</key><string>APPL</string>
<key>CFBundleShortVersionString</key><string>1.0</string>
<key>CFBundleVersion</key><string>1</string>
<key>LSMinimumSystemVersion</key><string>$MIN_MACOS</string>
<key>NSHighResolutionCapable</key><true/>
<key>NSSpeechRecognitionUsageDescription</key><string>Quest Screens turns what you say into the headset microphone into typed text.</string>
<key>NSCameraUsageDescription</key><string>Quest Screens shows the Desk View camera (your keyboard and trackpad) in the headset.</string>
</dict></plist>
PLIST
  # Sign with a stable certificate, not ad-hoc ("-"). macOS ties the Screen Recording
  # permission to the signature; an ad-hoc signature changes on every build, so the
  # permission would be lost after each rebuild (seen 2026-11-27). The default is the
  # certificate given in SIGN_IDENTITY (its name, or its SHA-1 from
  # `security find-identity -v -p codesigning`). Set SIGN_IDENTITY=...;
  # if the certificate is missing, fall back to ad-hoc and say so.
  local identity="${SIGN_IDENTITY:-none set}"
  if security find-identity -v -p codesigning | grep -q "$identity"; then
    codesign --force --sign "$identity" "$APP" >/dev/null 2>&1
  else
    echo "warning: signing identity $identity not found; signing ad-hoc (Screen Recording must be re-granted after each build)" >&2
    codesign --force --sign - "$APP" >/dev/null
  fi
  echo "built $APP"
}

case "${1:-build}" in
  build)    build ;;
  test)     mkdir -p tmp
            # The logic tests are their own small program: every file in Sources/ except main.swift
            # (which starts the app) plus Tests/main.swift.
            swiftc -import-objc-header Sources/CGVirtualDisplay.h -o tmp/logic-tests $(ls Sources/*.swift | grep -v '/main.swift$') Tests/main.swift
            ./tmp/logic-tests ;;
  selftest) build; "$BIN" --selftest ;;
  snapshot) build; "$BIN" --snapshot "$PWD/snapshot.png"; echo "wrote $PWD/snapshot.png" ;;
  run)      build; open "$APP" ;;
  clean)    rm -rf "$APP" tmp snapshot*.png; echo "cleaned" ;;
  *)        awk 'NR>1 && !/^#/{exit} NR>1{print}' "$0"; exit 2 ;;
esac
