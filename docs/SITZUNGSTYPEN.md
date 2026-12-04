# Sitzungstypen – Stand & Kandidaten

Übersicht, welche Verbindungsarten IT-Desk unterstützt und welche als Nächstes sinnvoll sind. Die Reihenfolge der Kandidaten ist ein Vorschlag nach Nutzen für den IT-Betrieb und Aufwand.

## Vorhanden

| Typ | Umsetzung | Hinweise |
|---|---|---|
| RDP | eingebettet (IronRDP) oder extern (mstsc / FreeRDP) | NLA/TLS mit Kerberos oder NTLM, Zertifikatsprüfung (TOFU), dynamische Größe mit HiDPI-Skalierung, Verbindungsbroker, Ton, Laufwerke und Smartcard (Windows), Text-Zwischenablage (Windows), Windows-Taste/Alt+Tab; RD-Gateway, Drucker und Multi-Monitor automatisch extern |
| SSH | eingebettet (eigenes Terminal) | Schlüssel aus Bibliothek oder Datei (mit Passphrase), Agent (OpenSSH/Pageant/`SSH_AUTH_SOCK`), mehrere Jump-Hosts, Port-Weiterleitung mit Status im Tab, OTP, Hervorhebung pro Sitzung/Ordner, Terminal-Darstellung pro Sitzung |
| SFTP | eingebettet (Dateibrowser-Tab) | aus jeder SSH-Sitzung („Dateien“) oder Kontextmenü; Ordner hoch-/herunterladen, Rechte ändern |
| Web | Standardbrowser, Favicon | eingebettet (WebView) geplant |
| VNC | extern (TightVNC, TigerVNC, RealVNC, UltraVNC) | Passwort per Zwischenablage |
| TeamViewer | extern (`-i ID`, sonst URI) | Passwort per Zwischenablage |
| AnyDesk | extern (`--with-password` über stdin) | |

### RDP eingebettet – Funktionsumfang und Rückfall auf extern

Die Einstellungen stehen im Sitzungseditor im Abschnitt **RDP**. Was der eingebettete Tab (IronRDP) nicht kann, startet **automatisch extern** (Windows: mstsc, macOS/Linux: FreeRDP); die Statusleiste nennt den Grund. Für mstsc erzeugt IT-Desk dazu eine kurzlebige `.rdp`-Datei im Temp-Ordner (ohne Passwort, nach 45 Sekunden gelöscht); ohne besondere Einstellungen startet mstsc wie bisher mit `/v:` und seinen Standardwerten.

| Punkt | Eingebettet | Extern |
|---|---|---|
| Kerberos | Ja: bei Hostnamen wird per Negotiate angemeldet – Kerberos, wenn zur Domäne des Benutzers ein KDC gefunden wird (KDC-Anfragen über TCP bzw. KDC-Proxy), sonst NTLM. Scheitert Kerberos selbst (kein KDC, unbekannter Dienstname, Ticket abgelehnt), folgt automatisch ein zweiter Versuch mit NTLM. Bei IP-Adressen gleich NTLM. | Lehnt der Server NTLM ab (NTLM gesperrt, „Protected Users“) und ist Kerberos nicht möglich, öffnet die Sitzung automatisch extern. |
| Verbindungsbroker / Umleitung | Ja: die Umleitung wird verfolgt – Verbindung direkt zum Zielserver (FQDN, sonst Netzwerkadresse), auch bei Umleitung während der Sitzung; höchstens drei Umleitungen. | Enthält die Umleitung nur ein Routing-Token (kein Zielserver), kann IronRDP das Token nicht mitsenden → automatisch extern. |
| RD-Gateway | – (IronRDP kann nur RDCleanPath über Devolutions Gateway) | Immer extern: mstsc `gatewayhostname`, FreeRDP 3 `/gateway:g:…`, FreeRDP 2 `/g:`. Ohne eigenen Gateway-Benutzer gelten die Sitzungsdaten auch fürs Gateway (`promptcredentialonce`); mit eigenem Benutzer fragt mstsc/FreeRDP das Gateway-Passwort selbst ab (es wird nicht gespeichert und nie auf die Befehlszeile gelegt). |
| HiDPI | Ja: der Desktop wird in physischen Pixeln angefordert und der Skalierungsfaktor (DesktopScaleFactor/DeviceScaleFactor) über einen eigenen Display-Control-Kanal gemeldet, auch beim Wechsel auf einen Bildschirm mit anderer Skalierung. Ohne Display Control (ältere Server) bleibt die Auflösung, die Schrift dann klein. | – |
| Windows-Taste, Alt+Tab | Ja (Windows, pro Sitzung einschaltbar): Low-Level-Tastatur-Hook wie bei mstsc, nur solange der RDP-Tab den Fokus hat und das Fenster aktiv ist (Windows-Taste, Alt+Tab, Alt+Esc, Strg+Esc, Alt+Leertaste). Win+L und Strg+Alt+Entf bleiben beim lokalen Windows. | – |
| Pause-Taste | Ja (Präfix E1; Strg+Pause sendet Untbr). | – |
| Ton | Ja: lokal abspielen (RDPSND), auf dem Server lassen oder aus. Ohne Audiogerät erscheint ein Hinweis. | mstsc `audiomode`, FreeRDP `/sound` bzw. `/audio-mode:` |
| Laufwerke | Windows: alle lokalen Laufwerke (fest, wechselbar, Netzwerk) | macOS/Linux automatisch extern (`/drives`); mstsc `drivestoredirect:s:*` |
| Smartcard | Windows: Durchreichen an den lokalen Smartcard-Dienst (WinSCard) | macOS/Linux automatisch extern (`/smartcard`) |
| Drucker | – (IronRDP hat keine Druckerumleitung) | Immer extern (`redirectprinters`, `/printer`) |
| Mehrere Monitore | – (ein Tab = ein Monitor) | Immer extern (`use multimon`, `/multimon`) |
| Zwischenablage auf macOS/Linux | Nicht möglich: IronRDP liefert nur ein Windows-Backend, und die .NET-Bindings bieten keine Schnittstelle für ein eigenes. Unter Windows Text in beide Richtungen; Dateien über die Zwischenablage sind abgeschaltet. | FreeRDP bringt eine eigene Zwischenablage mit. |
| Ohne Display Control | Ältere Server ohne dynamische Größe: Bild wird verkleinert; beim nächsten Verbinden passt die Größe wieder. | – |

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
