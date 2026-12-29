#!/bin/bash
# Builds the Debian package: dist/paneo-device_<version>-1_<arch>.deb
#
# Runs on Linux (needs dpkg-deb). Self-contained single file, no .NET runtime needed on the device.
# On Windows use packaging/build.ps1, which publishes there and runs this script in Docker.
# Prerequisites: .NET 10 SDK, Node.js + npm (frontend), dpkg-deb
#   sudo apt install dotnet-sdk-10.0
# ARCH=arm64 builds for another architecture (Raspberry Pi OS 64 bit).
# SKIP_PUBLISH=1 packages an existing publish output in build/publish-<rid>.
set -euo pipefail
cd "$(dirname "$0")/.."

ARCH=${ARCH:-$(dpkg --print-architecture)}
case "$ARCH" in
    amd64) RID=linux-x64 ;;
    arm64) RID=linux-arm64 ;;
    *) echo "unsupported architecture $ARCH" >&2; exit 1 ;;
esac
VERSION=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props)
PKG_VERSION="${VERSION}-1"

OUT=build/publish-$RID
# Outside of the source tree: on a mounted Windows folder the file modes cannot be set.
TMP=$(mktemp -d)
trap 'rm -rf "$TMP"' EXIT
ROOT=$TMP/root

if [ -z "${SKIP_PUBLISH:-}" ]; then
    rm -rf "$OUT"
    echo ">> dotnet publish ($RID, self-contained single file)"
    dotnet publish Paneo-Device.Host/Paneo-Device.Host.csproj -c Release -r "$RID" --self-contained \
        -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o "$OUT"
fi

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
