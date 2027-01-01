#!/bin/bash
# Builds the DeviceHaven app for Macs (Apple silicon, macOS 14+) and zips it to where the agent's project picks it up.
# Needs only Xcode's command line tools. Signed ad hoc; it needs no permissions from macOS, so a new build changes nothing for people.
set -euo pipefail
cd "$(dirname "$0")"
OUT=${1:-$PWD/out}
APP="$OUT/DeviceHaven.app"
rm -rf "$OUT"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources" "$OUT/icon.iconset"
cp Info.plist "$APP/Contents/"
# The same page as the Windows app, which says "PC" where this one says "Mac".
perl -pe 's/\bPC\b/Mac/g; s/\bPCs\b/Macs/g' ../DeviceHaven.Tray/Portal/portal.html > "$APP/Contents/Resources/portal.html"
for SIZE in 16 32 128 256 512; do
  sips -s format png -z $SIZE $SIZE ../../assets/brand/DeviceHaven-App-Icon.png --out "$OUT/icon.iconset/icon_${SIZE}x$SIZE.png" >/dev/null
  sips -s format png -z $((SIZE * 2)) $((SIZE * 2)) ../../assets/brand/DeviceHaven-App-Icon.png --out "$OUT/icon.iconset/icon_${SIZE}x$SIZE@2x.png" >/dev/null
done
iconutil -c icns "$OUT/icon.iconset" -o "$APP/Contents/Resources/AppIcon.icns"
xcrun clang -arch arm64 -mmacosx-version-min=14.0 -fobjc-arc -O2 -Wall -Wextra -Wno-unused-parameter -Werror \
  -framework AppKit -framework IOKit -framework WebKit ./*.m -o "$APP/Contents/MacOS/DeviceHaven"
codesign --force --sign - --identifier com.devicehaven.app "$APP"
codesign --verify --strict "$APP"
# The same content makes the same file, so the agent only replaces the app when something in it changed.
find "$APP" -exec touch -h -t 202601010000 {} +
(cd "$OUT" && ditto -c -k --norsrc --noextattr --keepParent DeviceHaven.app app.zip)
ls -la "$OUT/app.zip"
