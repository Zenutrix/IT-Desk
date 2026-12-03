# Sitzungstypen – Stand & Kandidaten

Übersicht, welche Verbindungsarten IT-Desk unterstützt und welche als Nächstes sinnvoll sind. Die Reihenfolge der Kandidaten ist ein Vorschlag nach Nutzen für den IT-Betrieb und Aufwand.

## Vorhanden

| Typ | Umsetzung | Hinweise |
|---|---|---|
| RDP | extern (mstsc / FreeRDP) | eingebettet über IronRDP geplant |
| SSH | eingebettet (eigenes Terminal) | Schlüssel aus Bibliothek, Agent (OpenSSH/Pageant), Jump-Host, Port-Weiterleitung, OTP, Hervorhebung |
| SFTP | eingebettet (Dateibrowser-Tab) | aus jeder SSH-Sitzung („Dateien“) oder Kontextmenü |
| Web | Standardbrowser, Favicon | eingebettet (WebView) geplant |
| VNC | extern (TightVNC, TigerVNC, RealVNC, UltraVNC) | Passwort per Zwischenablage |
| TeamViewer | extern (`-i ID`, sonst URI) | Passwort per Zwischenablage |
| AnyDesk | extern (`--with-password` über stdin) | |

## Kandidaten

### Hohe Priorität

| Typ | Nutzen | Umsetzung | Aufwand |
|---|---|---|---|
| **Telnet** | Alte Switches, Konsolenserver, Drucker | eingebettet im vorhandenen Terminal, eigener Telnet-Client (RFC 854, NAWS, kein Klartext-Passwort speichern ohne Warnung) | klein |
| **Seriell (COM/USB-Konsole)** | Erstkonfiguration von Switches/Firewalls | eingebettet im Terminal über `System.IO.Ports`. Baudrate, Parität, Flusssteuerung pro Sitzung | klein–mittel |
| **PowerShell Remoting / WinRM** | Windows-Server ohne RDP verwalten | extern (`pwsh -c Enter-PSSession`) oder eingebettet über ein PTY | mittel |
| **RDP-Gateway / RD Web** | Zugriff über RD-Gateway | Gateway-Feld in RDP-Sitzungen, Übergabe an mstsc/FreeRDP (`/g:`) | klein |
| **Zugangsdaten (ohne Verbindung)** | Admin-Konten, WLAN-Schlüssel, Lizenzen, Router-PINs | neuer Eintragstyp ohne Host: nur Felder, Passwort und OTP | klein |
| **Dokument / Notiz** | Netzpläne, Checklisten pro Kunde | Eintragstyp mit Markdown-Text und Anhängen in der Datenquelle | mittel |

### Mittlere Priorität

| Typ | Nutzen | Umsetzung | Aufwand |
|---|---|---|---|
| **FTP / FTPS** | Altsysteme, Webhosting | Dateibrowser wie SFTP, z. B. über FluentFTP | mittel |
| **SCP** | Server ohne SFTP-Subsystem | über SSH.NET (`ScpClient`) im SFTP-Browser als Rückfall | klein |
| **Mosh** | stabile SSH-Sitzungen über schlechte Leitungen | extern (`mosh`), eingebettet aufwendig | klein (extern) |
| **Proxmox / ESXi / Hyper-V-Konsole** | VM-Konsolen direkt öffnen | Web-Konsole per URL bzw. `vmconnect.exe` (Hyper-V) | klein–mittel |
| **iDRAC / iLO / IPMI** | Server-Fernwartung (Out-of-Band) | Web-Sitzung mit Typ-Symbol und optional `ipmitool sol activate` im Terminal | klein |
| **Datenbank (SQL Server / PostgreSQL / MySQL)** | Schnell auf DB-Server | extern: SSMS (`-S -U`), pgAdmin/psql, DBeaver mit Zugangsdaten | klein |
| **Windows-Freigabe (SMB)** | `\\server\share` mit Zugangsdaten | `net use` bzw. Explorer, Zugangsdaten per Windows-Anmeldeinformationen | klein |
| **Splashtop / RustDesk / Chrome Remote Desktop** | weitere Fernwartungswerkzeuge | externe Starter wie TeamViewer/AnyDesk (ID + Passwort per Zwischenablage) | klein |

### Später / nur bei Bedarf

| Typ | Grund |
|---|---|
| X2Go / NoMachine (NX) | Linux-Desktops; extern über die jeweiligen Clients |
| Citrix (ICA) | ICA-Datei erzeugen und an Workspace übergeben |
| Kubernetes (`kubectl exec`) / Docker (`docker exec`) | Terminal-Sitzungen in Containern. Benötigt lokales kubectl/docker |
| Azure Bastion / AWS SSM | Cloud-Zugänge über CLI-Werkzeuge (`az network bastion ssh`, `aws ssm start-session`) |
| VPN vor der Sitzung | „Vorher verbinden“: VPN-Profil (WireGuard/OpenVPN/rasdial) automatisch starten |

## Gemeinsame Bausteine

Diese Bausteine machen neue Typen günstig:

- **Externe Starter** (`IConnectionLauncher`, siehe ITDesk.Protocols.Remote):
  - Programm suchen.
  - Argumente ohne Passwort übergeben.
  - Passwort per Zwischenablage (30 s) oder stdin.
- **Terminal-Tab** (`ITerminalConnection`):
  - Telnet, Seriell, kubectl usw. liefern nur Bytes rein und raus.
  - Darstellung, Hervorhebung, Schrift und Kopieren gibt es dazu.
- **Dateibrowser** (SFTP-Tab): FTP und SCP können dieselbe Oberfläche nutzen.
- **OTP und Passwort-Generator** gelten für alle Typen.
