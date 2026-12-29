#!/bin/bash
# Builds the RPM package for Rocky / Fedora / RHEL: dist/paneo-device-<version>-1.<arch>.rpm
#
# Runs on Linux (needs rpmbuild: sudo dnf install rpm-build). On Windows use packaging/build.ps1.
# ARCH=arm64 builds for another architecture, SKIP_PUBLISH=1 packages an existing publish output
# in build/publish-<rid>.
set -euo pipefail
cd "$(dirname "$0")/.."

ARCH=${ARCH:-$(uname -m)}
case "$ARCH" in
    amd64|x86_64) RID=linux-x64; RPM_ARCH=x86_64 ;;
    arm64|aarch64) RID=linux-arm64; RPM_ARCH=aarch64 ;;
    *) echo "unsupported architecture $ARCH" >&2; exit 1 ;;
esac
VERSION=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props)
OUT=build/publish-$RID

if [ -z "${SKIP_PUBLISH:-}" ]; then
    rm -rf "$OUT"
    echo ">> dotnet publish ($RID, self-contained single file)"
    dotnet publish Paneo-Device.Host/Paneo-Device.Host.csproj -c Release -r "$RID" --self-contained \
        -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o "$OUT"
fi

TMP=$(mktemp -d)
trap 'rm -rf "$TMP"' EXIT
rpmbuild -bb packaging/rpm/paneo-device.spec --target "$RPM_ARCH-linux" \
    --define "_topdir $TMP" \
    --define "pkg_version $VERSION" \
    --define "source_dir $PWD" \
    --define "publish_dir $PWD/$OUT"

mkdir -p dist
cp "$TMP/RPMS/$RPM_ARCH/"*.rpm dist/
echo ">> $(ls dist/paneo-device-"$VERSION"-1."$RPM_ARCH".rpm)"
