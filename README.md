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

## Zeitpläne anzeigen (Player)

Der Agent holt die Zeitpläne, denen das Gerät im Management zugewiesen ist, samt Dateien über den
Worker und speichert sie unter `<state_dir>/content`. Änderungen kommen mit dem nächsten
Status-Intervall an. Ist der Worker nicht erreichbar oder startet das Gerät neu, läuft der zuletzt
geladene Plan weiter (Wiederholungen sind 31 Tage im Voraus berechnet).

Solange das Gerät auf die Freigabe wartet, zeigt die Seite den Fingerprint groß an. `/` leitet auf
`/player` weiter.

Angezeigt wird der Inhalt von der Webseite <http://localhost:5080/player> in einem Browser im
Kiosk-Modus, der Ton ohne Klick abspielen darf.

- **Windows:** mit `player.open_browser: true` (oder `--open-player`) öffnet der Agent selbst Edge
  bzw. Chrome im Vollbild.
- **Ubuntu (Paket):** der Systemdienst kann keine Fenster öffnen. Einmalig den Autostart für den
  angemeldeten Benutzer einrichten:
  `cp /usr/share/paneo-device/paneo-player.desktop ~/.config/autostart/`

Von Hand:

```bash
chromium --kiosk --noerrdialogs --autoplay-policy=no-user-gesture-required http://localhost:5080/player
```

```powershell
Start-Process msedge -ArgumentList '--kiosk http://localhost:5080/player --edge-kiosk-type=fullscreen --autoplay-policy=no-user-gesture-required'
```

Videos werden **mit Ton** abgespielt. Browser erlauben das ohne Benutzeraktion nur mit
`--autoplay-policy=no-user-gesture-required` (wie oben); ohne diese Option läuft das Video stumm,
bis einmal auf die Seite geklickt wird. Zeigen mehrere Bereiche gleichzeitig Videos, sind alle zu
hören. Welche Videoformate abspielbar sind, hängt vom Browser ab: MP4 (H.264) und
WebM sind sicher, MOV, MKV und AVI oft nicht – solche Dateien werden in einer Diashow übersprungen.

## Dienst

```bash
systemctl status paneo-device
sudo systemctl restart paneo-device
journalctl -u paneo-device -f
```

Der Dienst läuft als **root**, weil das Management darüber eine Root-Shell, Updates und Services
anbietet (siehe unten).

## Verwaltung aus dem Management (nur Linux)

Unter **Geräte → Verwalten** stehen für verbundene Linux-Geräte zur Verfügung:

- **Terminal:** Login-Shell als root auf einem Pseudo-Terminal.
- **Updates:** `apt-get update` + `apt list --upgradable` bzw. `dnf check-update`, Installation mit
  `apt-get upgrade --with-new-pkgs` bzw. `dnf upgrade`. Der Agent wählt die Befehle selbst. Das Upgrade
  läuft als eigene Unit `paneo-upgrade` und wird durch eine getrennte Verbindung nicht abgebrochen.
- **Services:** `systemctl status`, Starten, Stoppen und Neustarten einer festen Liste. Neue Dienste in
  [SystemCommands.cs](Paneo-Device.Core/SystemCommands.cs) bei `AptServices` bzw. `DnfServices` eintragen und
  den Agent neu ausrollen. Dienste in `RestartOnly` (Agent, Netzwerk, DNS) lassen sich nur neu starten.

Die Verbindung läuft Browser → Master (WebSocket) → Worker → Gerät (gRPC/mTLS); öffnen dürfen sie nur
Admins. **Wer Admin im Management ist (oder Master bzw. Worker kontrolliert), hat damit root auf den
Geräten.**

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
sudo rm -rf /var/lib/paneo-device/*
sudo systemctl start paneo-device
```

Ein abgelaufenes Zertifikat erkennt der Agent
selbst und registriert sich dann automatisch neu.

## Entwicklung

Voraussetzung: .NET 10 SDK und Node.js (npm) für das Frontend.

Die Webseite läuft auf <http://localhost:5080>, änderbar über `http.listen`, `--http-listen` oder
`PANEO_HTTP_LISTEN`. Zum Entwickeln am Frontend den Host starten und in `paneo-device.ui` `npm run dev`
ausführen (Vite leitet `/api` an den Host weiter).

```bash
dotnet build paneo-device.slnx
dotnet test --solution paneo-device.slnx
dotnet run --project Paneo-Device.Host -- --help
```

| Pfad | Inhalt |
|---|---|
| `Paneo-Device.Host/` | das Programm `paneo-device`: Konfiguration, Logging, startet Agent und Kestrel |
| `Paneo-Device.Web/` | liefert Webseite und lokale API (`/api/info`, `/health`) aus |
| `paneo-device.ui/` | React-Frontend (Vite), wird beim Build in `Paneo-Device.Web` eingebettet |
| `Paneo-Device.Core/` | Klassenbibliothek mit der eigentlichen Logik (Registrierung, mTLS, Status, Displays), nutzbar für weitere Tools |
| `Paneo-Device.Core/Protos/device.proto` | gRPC-Vertrag mit dem Worker (Client wird von `Grpc.Tools` generiert) |
| `Paneo-Device.Tests/` | xUnit-Tests (Konfiguration, EDID, Zertifikate, …) |
| `Directory.Build.props` | gemeinsame Einstellungen und Versionsnummer aller Projekte |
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

Die Vorlage [Paneo-Device.Host/config.yml](Paneo-Device.Host/config.yml) wird beim Build bzw. Publish neben
die exe kopiert. Der Zustand liegt bewusst nicht im `bin`-Ordner, damit ein Rebuild das Gerät nicht
neu registriert. Läuft der Agent unter einem anderen Benutzer (z. B. als Dienst), am besten
`device.state_dir` fest setzen.

## Bauen

| Ziel | Befehl | Ergebnis |
|---|---|---|
| Windows, .NET-Runtime installiert | `dotnet publish Paneo-Device.Host -p:PublishProfile=win-x64` | `bin/publish/win-x64/` (exe ~2 MB + `config.yml`) |
| Windows, ohne installierte Runtime | `dotnet publish Paneo-Device.Host -p:PublishProfile=win-x64-selfcontained` | `bin/publish/win-x64-selfcontained/` |
| Linux, self-contained (wie im .deb) | `dotnet publish Paneo-Device.Host -p:PublishProfile=linux-x64` | `bin/publish/linux-x64/paneo-device` |

Alle Builds sind normale .NET-Anwendungen (JIT, kein Native AOT). Die self-contained Varianten
bringen die Runtime mit, auf dem Gerät muss also kein .NET installiert sein. Die systemd-Unit
setzt deshalb bewusst kein `MemoryDenyWriteExecute=yes`, das würde den JIT blockieren.

### Paket bauen

Unter Windows (.NET 10 SDK, Node.js und Docker Desktop):

```powershell
.\packaging\build.ps1                               # Debian / Ubuntu x64
.\packaging\build.ps1 -Arch arm64                   # Raspberry Pi OS 64 bit
.\packaging\build.ps1 -Format rpm                   # Rocky / Fedora / RHEL
```

Unter Linux direkt: `packaging/build-deb.sh` bzw. `packaging/build-rpm.sh` (braucht `rpmbuild`), mit
`ARCH=arm64` für den Pi. Die Pakete landen in `dist/`. Zur Laufzeit wird OpenSSL 3 benötigt.
