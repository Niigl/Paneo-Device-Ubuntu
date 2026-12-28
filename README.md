# Paneo Device Agent

Agent für Geräte (z. B. Displays/Kiosk-PCs) unter Ubuntu und Windows, geschrieben in C# (.NET 10). Er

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
| `/usr/lib/systemd/system/paneo-device.service` | systemd-Dienst, wird aktiviert und gestartet |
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
log_level: info                                 # error, warn, info, debug, trace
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

Voraussetzung: .NET 10 SDK.

```bash
dotnet build paneo-device.slnx
dotnet test --solution paneo-device.slnx
dotnet run --project Paneo-Device -- --help
```

| Pfad | Inhalt |
|---|---|
| `Paneo-Device/` | der Agent (Konsolenanwendung, Assembly `paneo-device`) |
| `Paneo-Device/Protos/device.proto` | gRPC-Vertrag mit dem Worker (Client wird von `Grpc.Tools` generiert) |
| `Paneo-Device.Tests/` | xUnit-Tests (Konfiguration, EDID, Zertifikate, …) |
| `packaging/` | Beispielkonfiguration, systemd-Unit, Debian-Maintainer-Skripte, `build-deb.sh` |

Gegen einen Worker unter Windows aus WSL heraus: [scripts/run-wsl-dev.sh](scripts/run-wsl-dev.sh).

## Windows

Der Agent läuft unter Windows genauso (Registrierung, mTLS, Status, Zertifikatsverlängerung).

| | Linux | Windows |
|---|---|---|
| Konfiguration | `/etc/paneo/config.yml` | `config.yml` neben `paneo-device.exe` |
| Zustand | `/var/lib/paneo-device` | `%LOCALAPPDATA%\paneo-device` |
| Displays | `/sys/class/drm` + EDID | DisplayConfig-API + EDID aus der Registry |
| CPU / RAM | `/proc` | Windows-API |

Die Vorlage [Paneo-Device/config.yml](Paneo-Device/config.yml) wird beim Build bzw. Publish neben
die exe kopiert. Der Zustand liegt bewusst nicht im `bin`-Ordner, damit ein Rebuild das Gerät nicht
neu registriert. Läuft der Agent unter einem anderen Benutzer (z. B. als Dienst), am besten
`device.state_dir` fest setzen.

## Bauen

| Ziel | Befehl | Ergebnis |
|---|---|---|
| Windows, .NET-Runtime installiert | `dotnet publish Paneo-Device -p:PublishProfile=win-x64` | `bin/publish/win-x64/` (exe ~2 MB + `config.yml`) |
| Windows, ohne installierte Runtime | `dotnet publish Paneo-Device -p:PublishProfile=win-x64-selfcontained` | `bin/publish/win-x64-selfcontained/` |
| Linux, Native AOT (für das .deb) | `dotnet publish Paneo-Device -p:PublishProfile=linux-x64` | `bin/publish/linux-x64/` – **nur unter Linux** |
| Linux ohne AOT, auch von Windows aus | `dotnet publish Paneo-Device -p:PublishProfile=linux-x64-portable` | `bin/publish/linux-x64-portable/paneo-device` |

Native AOT wird nur für Linux-Ziele verwendet (`-r linux-*`), alle anderen Builds sind normale
.NET-Anwendungen. Überschreiben mit `-p:PublishAot=true|false`. Die AOT-/Trim-Analyse läuft bei
jedem Build mit, der Code bleibt also AOT-tauglich.

Die portable Linux-Variante nutzt den JIT. Als systemd-Dienst dann `MemoryDenyWriteExecute=yes`
aus der Unit entfernen, sonst kann der JIT blockiert werden.

### Paket bauen

Native AOT kompiliert nicht über Betriebssysteme hinweg, das Paket wird daher unter Linux
(z. B. WSL) gebaut:

```bash
sudo apt install dotnet-sdk-10.0 clang zlib1g-dev   # einmalig
packaging/build-deb.sh                              # -> dist/paneo-device_<version>-1_<arch>.deb
```

Das Paket muss auf einer Ubuntu-Version gebaut werden, die nicht neuer ist als die der
Zielgeräte (glibc-Abhängigkeit). Zur Laufzeit wird zusätzlich OpenSSL (`libssl3`) benötigt.
