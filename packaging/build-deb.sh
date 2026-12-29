#!/bin/bash
# Builds the Debian package: dist/paneo-device_<version>-1_<arch>.deb
#
# Runs on Linux (e.g. WSL, needs dpkg-deb). Self-contained single file, no .NET runtime needed
# on the device (glibc dependency: build on an Ubuntu version not newer than the devices).
# Prerequisites: .NET 10 SDK, Node.js + npm (frontend), dpkg-deb
#   sudo apt install dotnet-sdk-10.0
set -euo pipefail
cd "$(dirname "$0")/.."

case "$(dpkg --print-architecture)" in
    amd64) RID=linux-x64 ;;
    arm64) RID=linux-arm64 ;;
    *) echo "unsupported architecture $(dpkg --print-architecture)" >&2; exit 1 ;;
esac
ARCH=$(dpkg --print-architecture)
VERSION=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props)
PKG_VERSION="${VERSION}-1"

OUT=build/publish
ROOT=build/deb
rm -rf "$OUT" "$ROOT"

echo ">> dotnet publish ($RID, self-contained single file)"
dotnet publish Paneo-Device.Host/Paneo-Device.Host.csproj -c Release -r "$RID" --self-contained \
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o "$OUT"

install -Dm755 "$OUT/paneo-device"                  "$ROOT/usr/bin/paneo-device"
install -Dm644 packaging/config.yml                 "$ROOT/etc/paneo/config.yml"
install -Dm644 packaging/debian/paneo-device.service "$ROOT/usr/lib/systemd/system/paneo-device.service"
install -Dm644 packaging/paneo-player.desktop        "$ROOT/usr/share/paneo-device/paneo-player.desktop"
install -Dm644 README.md                            "$ROOT/usr/share/doc/paneo-device/README.md"

mkdir -p "$ROOT/DEBIAN"
sed -e "s/@VERSION@/$PKG_VERSION/" -e "s/@ARCH@/$ARCH/" packaging/debian/control.in > "$ROOT/DEBIAN/control"
echo "Installed-Size: $(du -sk "$ROOT" --exclude=DEBIAN | cut -f1)" >> "$ROOT/DEBIAN/control"
install -m644 packaging/debian/conffiles "$ROOT/DEBIAN/conffiles"
for s in postinst prerm postrm; do
    install -m755 "packaging/debian/$s" "$ROOT/DEBIAN/$s"
done

mkdir -p dist
DEB="dist/paneo-device_${PKG_VERSION}_${ARCH}.deb"
dpkg-deb --build --root-owner-group "$ROOT" "$DEB"
echo ">> $DEB"
