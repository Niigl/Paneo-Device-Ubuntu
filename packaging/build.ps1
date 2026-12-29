# Builds a Linux package on Windows: publishes here, packages in a Docker container.
# Needs the .NET 10 SDK, Node.js and a running Docker Desktop.
#
#   .\packaging\build.ps1                  Debian / Ubuntu x64
#   .\packaging\build.ps1 -Arch arm64      Raspberry Pi OS 64 bit
#   .\packaging\build.ps1 -Format rpm      Rocky / Fedora / RHEL
param(
    [ValidateSet('amd64', 'arm64')] [string] $Arch = 'amd64',
    [ValidateSet('deb', 'rpm')] [string] $Format = 'deb',
    # Container that packages; needs dpkg-deb (deb) or dnf (rpm).
    [string] $Image
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$rid = if ($Arch -eq 'arm64') { 'linux-arm64' } else { 'linux-x64' }
$out = Join-Path $root "build\publish-$rid"

if (Test-Path $out) { Remove-Item -Recurse -Force $out }
dotnet publish (Join-Path $root 'Paneo-Device.Host\Paneo-Device.Host.csproj') -c Release -r $rid --self-contained `
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o $out
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

if ($Format -eq 'deb') {
    if (-not $Image) { $Image = 'debian:bookworm-slim' }
    $command = 'bash packaging/build-deb.sh'
}
else {
    if (-not $Image) { $Image = 'rockylinux:9' }
    $command = 'dnf install -y -q rpm-build && bash packaging/build-rpm.sh'
}
docker run --rm -v "${root}:/src" -w /src -e "ARCH=$Arch" -e SKIP_PUBLISH=1 $Image bash -c $command
if ($LASTEXITCODE -ne 0) { throw 'packaging failed' }
