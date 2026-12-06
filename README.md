# Paneo Device Agent

Agent für Ubuntu-Geräte (z. B. Displays/Kiosk-PCs). Er

1. erzeugt beim ersten Start einen privaten Schlüssel + CSR und gibt einen **Fingerprint** aus,
2. registriert sich beim **Worker** und wartet auf die Freigabe im Management-Frontend,
3. verbindet sich danach per **mTLS (gRPC)** mit dem Worker und meldet regelmäßig
   Systemwerte (CPU, RAM, Uptime, OS) und **angeschlossene Displays** (Name, Auflösung, Größe),
4. verlängert sein Zertifikat automatisch (nach 2/3 der Laufzeit, ohne neue Freigabe).

## Installation (Ubuntu)

```bash
sudo apt install ./paneo-device_0.1.0-1_amd64.deb
sudo nano /etc/paneo/config.yml          # worker.url + worker.grpc_endpoint eintragen
sudo systemctl restart paneo-device
journalctl -u paneo-device | grep fingerprint
```

Den angezeigten Fingerprint (z. B. `CB765901`) im Frontend unter **Geräte → Wartet auf Freigabe**
vergleichen und das Gerät freigeben. Kurz danach steht es dort als *Online*.

Das Paket installiert:

| Pfad | Inhalt |
|---|---|
| `/usr/bin/paneo-device` | der Agent |
| `/etc/paneo/config.yml` | Konfiguration (bleibt bei Updates erhalten) |
| `/lib/systemd/system/paneo-device.service` | systemd-Dienst, wird aktiviert und gestartet |
| `/var/lib/paneo-device/` | Schlüssel, Zertifikate, Device-ID (legt systemd an) |

Ohne ausgefüllte Konfiguration beendet sich der Dienst mit Exit-Code 78 und wird nicht
neu gestartet, bis `systemctl restart paneo-device` nach dem Anpassen der Datei.

## Dienst

```bash
systemctl status paneo-device
sudo systemctl restart paneo-device
journalctl -u paneo-device -f
```

Der Dienst läuft als eigener, unprivilegierter Benutzer (`DynamicUser`) und darf nur nach
`/var/lib/paneo-device` schreiben. Die Display-Erkennung liest `/sys/class/drm` und braucht
dafür keine Root-Rechte.

## Konfiguration

`/etc/paneo/config.yml` – alle Werte mit Erklärung stehen in der Datei selbst
([packaging/config.yml](packaging/config.yml)):

```yaml
worker:
  url: https://worker.example.com:7098            # HTTP-API des Workers (Pflicht)
  grpc_endpoint: https://worker.example.com:7052  # gRPC/mTLS nach der Freigabe (Pflicht)
  # grpc_domain: worker.example.com
  # ca_file: /etc/paneo/worker-ca.pem
device:
  # name: display-foyer
intervals:
  poll_seconds: 5
  status_seconds: 30
log_level: info
```

Reihenfolge (spätere gewinnen): Datei → Umgebungsvariablen (`PANEO_*`) → Parameter
(`paneo-device --help`). Eine andere Datei: `--config <pfad>` oder `PANEO_CONFIG`.

Voraussetzungen auf der Worker-Seite:

- die HTTP-API des Workers ist im Netz erreichbar (lauscht nicht nur auf `localhost`),
- sein HTTPS-Zertifikat ist für das Gerät vertrauenswürdig (öffentliche CA oder `worker.ca_file`),
- `Device:HostNames` des Workers enthält den Namen aus `worker.grpc_endpoint` (bzw. `grpc_domain`).

## Gerät neu registrieren

```bash
sudo systemctl stop paneo-device
sudo rm -rf /var/lib/private/paneo-device/*
sudo systemctl start paneo-device
```

(Mit `DynamicUser` liegt das Verzeichnis tatsächlich unter `/var/lib/private/paneo-device`,
`/var/lib/paneo-device` ist ein Link darauf.) Ein abgelaufenes Zertifikat erkennt der Agent
selbst und registriert sich dann automatisch neu.

## Entwicklung

```bash
cargo build              # protoc wird mitgeliefert (protoc-bin-vendored)
cargo test
```

Gegen einen Worker unter Windows aus WSL heraus: [scripts/run-wsl-dev.sh](scripts/run-wsl-dev.sh).

### Paket bauen

```bash
cargo install cargo-deb   # einmalig
cargo deb                 # -> target/debian/paneo-device_<version>-1_amd64.deb
```

Das Paket muss auf einer Ubuntu-Version gebaut werden, die nicht neuer ist als die der
Zielgeräte (glibc-Abhängigkeit).
