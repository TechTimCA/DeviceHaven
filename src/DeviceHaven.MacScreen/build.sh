#!/bin/bash
# Builds DeviceHaven Remote Screen (Apple silicon, macOS 14+) and zips it to where the agent's project picks it up.
# Needs only Xcode's command line tools. Signed ad hoc: see Screen.h for why it's hardly ever replaced.
set -euo pipefail
cd "$(dirname "$0")"
OUT=${1:-$PWD/out}
APP="$OUT/DeviceHaven Remote Screen.app"
rm -rf "$OUT"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources" "$OUT/icon.iconset"
cp Info.plist "$APP/Contents/"
for SIZE in 16 32 128 256 512; do
  sips -s format png -z $SIZE $SIZE ../../assets/brand/DeviceHaven-App-Icon.png --out "$OUT/icon.iconset/icon_${SIZE}x$SIZE.png" >/dev/null
  sips -s format png -z $((SIZE * 2)) $((SIZE * 2)) ../../assets/brand/DeviceHaven-App-Icon.png --out "$OUT/icon.iconset/icon_${SIZE}x$SIZE@2x.png" >/dev/null
done
iconutil -c icns "$OUT/icon.iconset" -o "$APP/Contents/Resources/AppIcon.icns"
xcrun clang -arch arm64 -mmacosx-version-min=14.0 -fobjc-arc -O2 -Wall -Wextra -Wno-unused-parameter -Wno-deprecated-declarations -Werror \
  -framework AppKit -framework ApplicationServices -framework Carbon -framework CoreMedia -framework CoreVideo -framework ImageIO -framework IOKit \
  -framework ScreenCaptureKit -framework VideoToolbox -lz ./*.m -o "$APP/Contents/MacOS/DeviceHaven Remote Screen"
codesign --force --sign - --identifier com.devicehaven.screen "$APP"
codesign --verify --strict "$APP"
(cd "$OUT" && ditto -c -k --norsrc --noextattr --keepParent "DeviceHaven Remote Screen.app" screen.zip)
ls -la "$OUT/screen.zip"
