<p align="center">
  <img src="assets/branding/01_Logos/original/IT-Desk-horizontal-original-600.png" alt="IT-Desk" width="360">
</p>

<p align="center"><strong>Deine Systeme. Ein Arbeitsplatz.</strong></p>

**IT-Desk** ist ein quelloffener Remote-Connection-Manager für Windows, macOS und Linux. Du organisierst RDP-, SSH-, Web- und viele weitere Sitzungen in Ordnern und öffnest sie direkt in Tabs. Die Daten liegen in einer verschlüsselten `.itdesk`-Datei oder im Team auf PostgreSQL bzw. Microsoft SQL Server, Ende-zu-Ende verschlüsselt und mit lokaler Kopie für den Offline-Betrieb.

> **Status: Beta.** IT-Desk ist nutzbar, aber noch nicht fertig. Fehler und Wünsche bitte als [Issue](https://github.com/Zenutrix/IT-Desk/issues) melden.

![IT-Desk Hauptfenster](docs/screenshots/hauptfenster.png)

## Herunterladen

Die aktuelle Version gibt es unter [Releases](https://github.com/Zenutrix/IT-Desk/releases).

| System | Datei | Hinweis |
|---|---|---|
| Windows 10/11 (x64) | `ITDesk-<version>-win-x64-Setup.exe` | Installation pro Benutzer, ohne Adminrechte; Updates kommen automatisch |
| Windows, portabel | `ITDesk-<version>-win-x64.zip` | Entpacken und `ITDesk.exe` starten |
| Linux (x64) | `ITDesk-<version>-linux-x64.tar.gz` | Entpacken und `ITDesk` starten |
| macOS (Apple Silicon) | `ITDesk-<version>-osx-arm64.tar.gz` | Entpacken und `ITDesk` starten |

Beta-Versionen sind als Vorabversion markiert. Prüfsummen stehen in `SHA256SUMS.txt`. Wie Updates signiert und verteilt werden, steht in [docs/RELEASES.md](docs/RELEASES.md).

## Auf einen Blick

| | |
|---|---|
| **Sitzungen in Tabs** | RDP (IronRDP) und SSH mit eigenem Terminal direkt im Fenster, dazu Telnet, serielle Konsole, Container, Weboberflächen (WebView2) und WinBox. Geteilte Ansicht für zwei Sitzungen nebeneinander. |
| **Viele Sitzungstypen** | VNC, TeamViewer, AnyDesk, RustDesk, Citrix, Datenbank-Clients, VM-Konsolen (Proxmox, ESXi, Hyper-V), iDRAC/iLO und mehr, jeweils mit Herstellerlogo. Übersicht: [docs/SITZUNGSTYPEN.md](docs/SITZUNGSTYPEN.md) |
| **Sicher** | Alles verschlüsselt (Argon2id, Envelope-Verschlüsselung), optional zweiter Faktor, Einmalcodes (TOTP) pro Sitzung, Prüfung von Host-Schlüsseln und RDP-Zertifikaten |
| **Im Team** | PostgreSQL 14–18 oder SQL Server 2016 SP1–2025: eigene Konten, Rollen (Nur lesen, Bearbeiten, Administrator), Änderungen anderer sofort sichtbar, offline weiterarbeiten |
| **SSH für Profis** | Schlüsselbibliothek, SSH-Agent, Jump-Hosts, Port-Weiterleitungen, SFTP-Dateibrowser, Syntax-Hervorhebung, Befehlsbausteine |
| **Schnell und sparsam** | Native Software (C#, Avalonia, Native AOT), keine Web-Oberfläche |

Alle Funktionen im Detail und die Tastenkürzel: [docs/FUNKTIONEN.md](docs/FUNKTIONEN.md)

## Screenshots

| | |
|---|---|
| ![Neuer Eintrag mit Herstellerlogos](docs/screenshots/neuer-eintrag.png) <br> **Neuer Eintrag:** Sitzungstyp wählen | ![Eintrag bearbeiten](docs/screenshots/eintrag-bearbeiten.png) <br> **Eintrag bearbeiten:** Verbindung und Anmeldung auf einer Seite |
| ![Terminal](docs/screenshots/terminal.png) <br> **Terminal:** eigenes xterm-kompatibles Terminal | ![Datenquellen](docs/screenshots/datenquellen.png) <br> **Datenquellen:** Dateien und Team-Server |
| ![Helles Design](docs/screenshots/hell.png) <br> **Helles Design** | ![Server einrichten](docs/screenshots/server-einrichten.png) <br> **Team-Server einrichten** |

Alle Screenshots zeigen frei erfundene Demo-Daten (`tools/DemoData`).

## Dokumentation

Technik: [docs/TECHSTACK.md](docs/TECHSTACK.md) · Messungen: [docs/MESSUNGEN.md](docs/MESSUNGEN.md) · Updates: [docs/UPDATES.md](docs/UPDATES.md) · Releases: [docs/RELEASES.md](docs/RELEASES.md)
Team-Server einrichten: [PostgreSQL](docs/SERVER-SETUP.md) · [SQL Server](docs/SQLSERVER-SETUP.md) · Was geplant ist: [docs/ROADMAP.md](docs/ROADMAP.md)

## Entwickeln

Voraussetzungen: .NET SDK 10, für Native-AOT-Builds unter Windows zusätzlich die Visual Studio Build Tools mit C++-Workload.

```powershell
dotnet build ITDesk.slnx
dotnet run --project src/ITDesk.App
```

Native-AOT-Release bauen:

```powershell
dotnet publish src/ITDesk.App -c Release -r win-x64 -o artifacts/app
```

Software-Rendering erzwingen (z. B. in VMs): Umgebungsvariable `ITDESK_RENDER=software`.

Demo-Datei mit fiktiven Beispieldaten erzeugen (Passwort steht in [tools/DemoData/Program.cs](tools/DemoData/Program.cs)):

```powershell
dotnet run --project tools/DemoData
```

Test-PostgreSQL aus `tools/dev-postgres` mit denselben Demo-Daten einrichten (Docker nötig, Anleitung in der `docker-compose.yml`):

```powershell
dotnet run --project tools/DemoData -- --postgres
```

## Struktur

| Pfad | Inhalt |
|---|---|
| `src/ITDesk.App` | Avalonia-Desktop-App |
| `src/ITDesk.Core` | Domänenmodell, Interfaces, Sync |
| `src/ITDesk.Crypto` | Tresor, Schlüsselableitung, Verschlüsselung |
| `src/ITDesk.Data.*` | `.itdesk`/SQLite, PostgreSQL, SQL Server |
| `src/ITDesk.Protocols.*` | RDP, SSH, Web |
| `src/ITDesk.Terminal` | Terminal-Emulator (VT100/xterm), unabhängig von der Oberfläche |
| `tools/AotProbe` | Prüft, ob alle Kernbibliotheken unter Native AOT laufen |
| `tools/DemoData` | Erzeugt eine Demo-`.itdesk`-Datei mit fiktiven Daten |
| `tools/ReleaseTool` | Signaturschlüssel, Release-Manifest erzeugen/signieren/prüfen |
| `.github/workflows` | CI (Build + Tests) und Release-Pipeline |
| `assets/branding` | Logo-Paket |

## Lizenz

IT-Desk steht unter der [GNU General Public License v3.0](LICENSE). Du darfst es frei nutzen, ändern und weitergeben. Veränderte Fassungen, die du weitergibst, müssen ebenfalls unter der GPL-3.0 mit Quellcode erscheinen.
