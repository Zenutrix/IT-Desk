# Sitzungstypen – Stand & Kandidaten

Übersicht, welche Verbindungsarten IT-Desk unterstützt und welche als Nächstes sinnvoll sind. Die Reihenfolge der Kandidaten ist ein Vorschlag nach Nutzen für den IT-Betrieb und Aufwand.

## Vorhanden

| Typ | Umsetzung | Hinweise |
|---|---|---|
| RDP | eingebettet (IronRDP) oder extern (mstsc / FreeRDP) | NLA/TLS, Zertifikatsprüfung (TOFU), dynamische Größe, Text-Zwischenablage (Windows); extern pro Sitzung oder über das Kontextmenü |
| SSH | eingebettet (eigenes Terminal) | Schlüssel aus Bibliothek oder Datei (mit Passphrase), Agent (OpenSSH/Pageant/`SSH_AUTH_SOCK`), mehrere Jump-Hosts, Port-Weiterleitung mit Status im Tab, OTP, Hervorhebung pro Sitzung/Ordner, Terminal-Darstellung pro Sitzung |
| SFTP | eingebettet (Dateibrowser-Tab) | aus jeder SSH-Sitzung („Dateien“) oder Kontextmenü; Ordner hoch-/herunterladen, Rechte ändern |
| Web | Standardbrowser, Favicon | eingebettet (WebView) geplant |
| VNC | extern (TightVNC, TigerVNC, RealVNC, UltraVNC) | Passwort per Zwischenablage |
| TeamViewer | extern (`-i ID`, sonst URI) | Passwort per Zwischenablage |
| AnyDesk | extern (`--with-password` über stdin) | |

### RDP eingebettet – offene Punkte

| Punkt | Stand |
|---|---|
| Kerberos | Nur NTLM. Verlangt der Server Kerberos (NTLM per Richtlinie gesperrt), extern verbinden. |
| Verbindungsbroker / Umleitung | Server-Umleitung (RD-Verbindungsbroker) wird erkannt und gemeldet, aber nicht verfolgt. |
| RD-Gateway | Nicht unterstützt (IronRDP kann nur RDCleanPath über Devolutions Gateway). |
| Zwischenablage auf macOS/Linux | IronRDP liefert nur ein Windows-Backend; dort bisher ohne Zwischenablage. Dateien über die Zwischenablage sind abgeschaltet. |
| Windows-Taste, Alt+Tab | Systemkürzel fängt Windows ab, bevor sie das Fenster erreichen (bräuchte einen Tastatur-Hook). |
| Pause-Taste | Nicht zugeordnet (Sonderfall E1-Präfix). |
| HiDPI | Der Desktop wird in geräteunabhängigen Pixeln angefordert und hochskaliert; die Übergabe des Skalierungsfaktors an den Server fehlt noch. |
| Ohne Display Control | Ältere Server ohne dynamische Größe: Bild wird verkleinert; beim nächsten Verbinden passt die Größe wieder. |
| Ton, Laufwerke, Drucker, Smartcard, Multi-Monitor | Noch nicht umgesetzt. |

### SSH – offene Punkte

| Punkt | Stand |
|---|---|
| Agent-Weiterleitung (`ssh -A`) | Nicht umgesetzt: SSH.NET bietet keine öffentliche Schnittstelle für Kanal-Anfragen (`auth-agent-req@openssh.com`) und eingehende Agent-Kanäle. |
| Externes Terminal | „In externem Terminal öffnen“ übergibt nur Host, Port und Benutzer – keine Jump-Hosts, Schlüsseldatei oder Weiterleitungen. |
| Passphrase von Standardschlüsseln | Passwortgeschützte Schlüssel aus `~/.ssh` werden übersprungen; als Schlüsseldatei eingetragen wird die Passphrase abgefragt. |
| Glocke mit Ton | Nur unter Windows (Systemton); macOS/Linux blinken nur. |
| SFTP | Kein Fortsetzen abgebrochener Übertragungen, keine Warteschlange für mehrere Übertragungen gleichzeitig. |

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
