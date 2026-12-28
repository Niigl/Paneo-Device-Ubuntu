#!/bin/bash
# Dev helper: installs the built .deb inside WSL and points the service at the worker
# running on the Windows host (same setup as run-wsl-dev.sh, but as systemd service).
#
#   wsl -d Ubuntu -- bash -l /mnt/c/Coding/paneo-device/scripts/wsl-install-test.sh
#
# Build the package first: packaging/build-deb.sh
# Needs sudo. Prerequisite: ASP.NET dev cert exported to $HOME/paneo/worker-dev-ca.pem
# (see run-wsl-dev.sh).
set -e
cd "$(dirname "$0")/.."

DEB=$(ls -t dist/paneo-device_*.deb | head -1)
HOST=$(ip route show default | awk '{print $3}')
echo ">> package: $DEB"
echo ">> Windows host from WSL: $HOST"

sudo apt-get install -y "./$DEB"

# The service runs as an unprivileged dynamic user: the CA file must be world-readable.
sudo install -m 0644 "$HOME/paneo/worker-dev-ca.pem" /etc/paneo/worker-dev-ca.pem

sudo cp /etc/paneo/config.yml /etc/paneo/config.yml.dist
sudo tee /etc/paneo/config.yml >/dev/null <<EOF
# WSL test configuration (written by scripts/wsl-install-test.sh)
worker:
  url: https://localhost:7098
  grpc_endpoint: https://$HOST:7052
  grpc_domain: localhost
  ca_file: /etc/paneo/worker-dev-ca.pem
  resolve: localhost=$HOST
device:
  name: wsl-ubuntu-service
intervals:
  poll_seconds: 5
  status_seconds: 15
log_level: info
EOF

sudo systemctl restart paneo-device
sleep 3
systemctl --no-pager status paneo-device | head -12
echo
journalctl -u paneo-device --no-pager -n 20 | grep -E "fingerprint|registration|error|ERROR" || true
