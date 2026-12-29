#!/bin/bash
# Dev helper: runs the device agent inside WSL against a worker running on the Windows host.
#
# WSL (NAT mode) cannot reach Windows "localhost", so the worker is addressed via the host IP.
# The worker's ASP.NET dev certificate is issued for "localhost", therefore the host name is
# kept and only resolved to the host IP (--worker-resolve / --grpc-domain).
#
# Prerequisites:
#   - .NET 10 SDK inside WSL (sudo apt install dotnet-sdk-10.0)
#   - worker listens on all interfaces (launch profile https://0.0.0.0:7098)
#   - ASP.NET dev cert exported to $HOME/paneo/worker-dev-ca.pem:
#       dotnet dev-certs https --export-path <file> --format Pem   (on Windows)
set -e
cd "$(dirname "$0")/.."
OUT=${PANEO_BUILD_DIR:-$HOME/.cache/paneo-device-build}
dotnet build Paneo-Device.Core/Paneo-Device.Core.csproj -nologo -v q -o "$OUT"

HOST=$(ip route show default | awk '{print $3}')
echo ">> Windows host from WSL: $HOST"

exec "$OUT/paneo-device" \
  --worker-url https://localhost:7098 \
  --worker-resolve "localhost=$HOST" \
  --worker-ca-file "$HOME/paneo/worker-dev-ca.pem" \
  --grpc-endpoint "https://$HOST:7052" \
  --grpc-domain localhost \
  --state-dir "$HOME/paneo/state" \
  --device-name "${PANEO_DEVICE_NAME:-wsl-ubuntu-test}" \
  --status-interval-secs "${PANEO_STATUS_INTERVAL:-15}" \
  "$@"
