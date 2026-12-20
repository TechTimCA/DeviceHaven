#!/bin/sh
# Builds devicehaven-server_<version>_<arch>.deb from a linux publish folder.
#   build-deb.sh <publish dir> <version> <amd64|arm64> <output dir>
set -eu
PUBLISH=$1; VERSION=$2; ARCH=$3; OUT=$4
HERE=$(cd "$(dirname "$0")" && pwd)
ROOT=$(mktemp -d)
install -d "$ROOT/DEBIAN" "$ROOT/opt/devicehaven/server" "$ROOT/etc/devicehaven" "$ROOT/lib/systemd/system" "$ROOT/usr/bin" "$ROOT/usr/lib/devicehaven"
cp -a "$PUBLISH"/. "$ROOT/opt/devicehaven/server/"
rm -f "$ROOT/opt/devicehaven/server/"*.pdb
install -m 0644 "$HERE/server.json" "$ROOT/etc/devicehaven/server.json"
install -m 0644 "$HERE/devicehaven-server.service" "$ROOT/lib/systemd/system/devicehaven-server.service"
install -m 0755 "$HERE/devicehaven-server" "$ROOT/usr/bin/devicehaven-server"
# Updates from the console: the server asks, this root helper (started by the .path unit) checks and installs.
install -m 0644 "$HERE/devicehaven-update.path" "$ROOT/lib/systemd/system/devicehaven-update.path"
install -m 0644 "$HERE/devicehaven-update.service" "$ROOT/lib/systemd/system/devicehaven-update.service"
install -m 0755 "$HERE/devicehaven-update" "$ROOT/usr/lib/devicehaven/devicehaven-update"
sed -e "s/@VERSION@/$VERSION/" -e "s/@ARCH@/$ARCH/" "$HERE/debian/control" > "$ROOT/DEBIAN/control"
echo "Installed-Size: $(du -sk "$ROOT" | cut -f1)" >> "$ROOT/DEBIAN/control"
install -m 0644 "$HERE/debian/conffiles" "$ROOT/DEBIAN/conffiles"
for s in postinst prerm postrm; do install -m 0755 "$HERE/debian/$s" "$ROOT/DEBIAN/$s"; done
mkdir -p "$OUT"
dpkg-deb --root-owner-group --build "$ROOT" "$OUT/devicehaven-server_${VERSION}_${ARCH}.deb"
rm -rf "$ROOT"
