# Sitzungstypen – Stand & Kandidaten

Übersicht, welche Verbindungsarten IT-Desk unterstützt und welche als Nächstes sinnvoll sind. Die Reihenfolge der Kandidaten ist ein Vorschlag nach Nutzen für den IT-Betrieb und Aufwand.

## Vorhanden

| Typ | Umsetzung | Hinweise |
|---|---|---|
| RDP | eingebettet (IronRDP) oder extern (mstsc / FreeRDP) | NLA/TLS mit Kerberos oder NTLM, Zertifikatsprüfung (TOFU), dynamische Größe mit HiDPI-Skalierung, Verbindungsbroker, Ton, Laufwerke und Smartcard (Windows), Text-Zwischenablage (Windows), Windows-Taste/Alt+Tab; RD-Gateway, Drucker und Multi-Monitor automatisch extern |
| SSH | eingebettet (eigenes Terminal) | Schlüssel aus Bibliothek oder Datei (mit Passphrase), Agent (OpenSSH/Pageant/`SSH_AUTH_SOCK`), mehrere Jump-Hosts, Port-Weiterleitung mit Status im Tab, OTP, Hervorhebung pro Sitzung/Ordner, Terminal-Darstellung pro Sitzung. Standard: nur moderne Verfahren; pro Sitzung „Ältere Verfahren erlauben“ für alte Geräte (SHA-1, CBC, 3DES, `hmac-md5`, Host-Schlüssel `ssh-rsa` und `ssh-dss`) |
| SFTP | eingebettet (Dateibrowser-Tab) | aus jeder SSH-Sitzung („Dateien“) oder Kontextmenü; Ordner hoch-/herunterladen, Rechte ändern. Ohne SFTP-Subsystem automatisch Rückfall über die SSH-Shell („SCP“: `ls`/`cat` auf derselben Verbindung) |
| Web | eingebettet (WebView2, Windows) oder Standardbrowser | Zugangsdaten-Vorbelegung (nur gleiche Herkunft), Basic-Auth, Zertifikatsabfrage; pro Sitzung „im Standardbrowser öffnen“; Favicon |
| VNC | extern (TightVNC, TigerVNC, RealVNC, UltraVNC) | Passwort per Zwischenablage |
| TeamViewer | extern (`-i ID`, sonst URI) | Passwort per Zwischenablage |
| AnyDesk | extern (`--with-password` über stdin) | |
| Telnet | eingebettet (Terminal) | eigener Client (RFC 854/1073/1091: ECHO, SGA, TTYPE, NAWS); optionales Auto-Login mit Warnung vor Klartext-Passwort |
| Seriell | eingebettet (Terminal) | `System.IO.Ports`; Baudrate, Datenbits, Parität, Stoppbits, Flusssteuerung, Zeilenende, lokales Echo pro Sitzung |
| PowerShell (WinRM) | extern (`pwsh`/`powershell -NoExit … Enter-PSSession`) | Passwort nur über eine Umgebungsvariable des Kindprozesses (wird sofort gelöscht), optional HTTPS |
| Zugangsdaten | ohne Verbindung | Benutzer, Passwort, OTP, URL; „Verbinden“ legt das Passwort in die Zwischenablage |
| Dokument | eingebettet (Tab) | Markdown (Überschriften, Listen, Aufgaben, Tabellen, Code, Links nur http/https/mailto), verschlüsselt in den Notizen |
| FTP / FTPS | eingebettet (Dateibrowser-Tab) | eigener Client: explizites/implizites TLS, PROT P, EPSV/PASV, MLSD/LIST; Zertifikatsabfrage mit Fingerabdruck |
| Mosh | extern (`mosh`) | |
| VM-Konsole | eingebettet (Web) oder extern | Proxmox (noVNC-URL aus Knoten + VM-ID), ESXi (`/ui/`), Hyper-V (`vmconnect`) |
| iDRAC / iLO / IPMI | eingebettet (Web) | Kontextmenü „Seriell über LAN (SOL)“: `ipmitool sol activate` im Terminal, Passwort über `IPMI_PASSWORD` |
| Datenbank | extern oder Terminal | SSMS, sqlcmd, psql, pgAdmin, mysql, DBeaver; Passwort über `SQLCMDPASSWORD`/`PGPASSWORD`/`MYSQL_PWD` bzw. Zwischenablage |
| Windows-Freigabe (SMB) | Explorer | Verbindung mit gespeicherten Zugangsdaten (`WNetAddConnection2`), dann `\\server\freigabe` öffnen |
| RustDesk / Splashtop / Chrome Remote Desktop | extern | RustDesk mit ID; Splashtop startet den Client (kein Direktaufruf mit ID); CRD im Browser |
| X2Go / NoMachine / Citrix | extern | X2Go über Sitzungsdatei, NoMachine über `nx://`, Citrix über eine erzeugte ICA-Datei |
| Zertifikat | ohne Verbindung | PEM in den Notizen; Übersicht zeigt Inhaber, Aussteller, Namen (SAN), SHA-256-Fingerabdruck und Ablauf (rot ab 30 Tagen vorher). Öffnen kopiert das PEM |
| WinBox (MikroTik) | Windows: im Tab (WinBox-Fenster eingebettet), Option „als eigenes Fenster“ und Kontextmenü „Extern öffnen“; sonst extern (`winbox`) | `winbox Adresse Benutzer Passwort`; Adresse auch als MAC-Adresse, Port nur wenn ≠ 8291. WinBox kennt nur diese Art der automatischen Anmeldung: Das Passwort steht in der Befehlszeile des WinBox-Prozesses. Gesucht wird in den Programmordnern, unter Downloads und Desktop (entpacktes ZIP) und im PATH; sonst bietet IT-Desk an, WinBox automatisch von download.mikrotik.com zu laden und unter `%LOCALAPPDATA%\IT-Desk\Tools\WinBox` (Linux `~/.local/share/IT-Desk/Tools/WinBox`) abzulegen, oder die Datei auszuwählen (Pfad wird gemerkt). macOS: Download des DMG im Browser |
| Container | eingebettet (Terminal über ConPTY) oder extern | `docker exec` / `kubectl exec` mit Kontext, Namespace, Container, Shell |
| Cloud-Shell | eingebettet (Terminal über ConPTY) oder extern | Azure Bastion (`az network bastion ssh`), AWS SSM (`aws ssm start-session`) |
| VPN vor der Sitzung | für alle Typen | rasdial, WireGuard, OpenVPN (bzw. `scutil`/`nmcli`); wartet bis zu 60 s |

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

Die übrigen bisherigen Kandidaten (Telnet, Seriell, PowerShell, Zugangsdaten, Dokument, FTP/FTPS, SCP-Rückfall, Mosh, VM-Konsolen, iDRAC/iLO/IPMI, Datenbank, SMB, Splashtop/RustDesk/Chrome Remote Desktop, X2Go/NoMachine, Citrix, Container, Azure Bastion/AWS SSM, VPN vor der Sitzung) sind umgesetzt – siehe oben.

### Neue Typen – offene Punkte

| Punkt | Stand |
|---|---|
| Dokument-Anhänge | Nur Text (Markdown). Anhänge bräuchten ein eigenes Speicherformat in allen Datenquellen. |
| Web eingebettet auf macOS/Linux | WebView2 gibt es nur unter Windows; dort öffnet der Standardbrowser. |
| Web eingebettet: Popups, Downloads | Neue Fenster und Downloads übernimmt WebView2 selbst (eigenes Fenster bzw. Download-Leiste). |
| Konsole (ConPTY) auf macOS/Linux | Kommandozeilen-Typen öffnen dort ein externes Terminal; Passwörter gehen dann über die Zwischenablage. |
| FTP: TLS-Sitzungswiederverwendung | Server, die für den Datenkanal zwingend die TLS-Sitzung des Steuerkanals verlangen (vsftpd `require_ssl_reuse`), funktionieren nur, wenn das Betriebssystem die Sitzung wiederverwendet. |
| SCP-Rückfall | Braucht eine POSIX-Shell mit `ls`, `cat`, `mkdir`, `mv`, `rm` (nicht auf reinen Windows-OpenSSH-Servern mit cmd). |
| Splashtop | Kein dokumentierter Aufruf mit Ziel – der Client wird nur gestartet. |
| NoMachine / X2Go | Aufrufe nach Herstellerdokumentation, ohne eigene Testumgebung. |
| WireGuard | `wireguard /installtunnelservice` braucht Administratorrechte. |
| Ältere IT-Desk-Versionen | Lesen neue Typen (als Zahl gespeichert) ohne Fehler, zeigen sie aber mit falschem Symbol/Typ an; Bearbeiten dort kann Optionen verlieren. |

## Gemeinsame Bausteine

Diese Bausteine machen neue Typen günstig:

- **Externe Starter** (`IConnectionLauncher`, siehe ITDesk.Protocols.Remote):
  - Programm suchen.
  - Argumente ohne Passwort übergeben.
  - Passwort per Zwischenablage (30 s) oder stdin.
- **Terminal-Tab** (`ITerminalConnection`):
  - Telnet, Seriell, kubectl usw. liefern nur Bytes rein und raus.
  - Darstellung, Hervorhebung, Schrift und Kopieren gibt es dazu.
- **Dateibrowser** (`IRemoteFileSystem`): SFTP, SCP-Rückfall und FTP/FTPS nutzen dieselbe Oberfläche.
- **Kommandozeilen-Typen** (`Commands`, `CommandSpec`): Aufrufe ohne Shell, Passwörter nur über Umgebungsvariablen des Kindprozesses; eingebettet über die Windows-Pseudokonsole (ConPTY).
- **Typ-Optionen** (`Entry.Options`): kleine Schlüssel/Wert-Liste pro Eintrag; unbekannte Felder späterer Versionen bleiben beim Speichern erhalten.
- **OTP und Passwort-Generator** gelten für alle Typen.
- **Wake-on-LAN** (MAC-Adresse, optional Broadcast-Adresse) und **Netzwerk prüfen** (Ping, Port, Traceroute) gibt es für alle Verbindungstypen im Kontextmenü; „vor dem Verbinden aufwecken“ pro Sitzung.
