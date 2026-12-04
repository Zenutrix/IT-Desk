# Sitzungstypen – Stand & Kandidaten

Übersicht, welche Verbindungsarten IT-Desk unterstützt und welche als Nächstes sinnvoll sind. Die Reihenfolge der Kandidaten ist ein Vorschlag nach Nutzen für den IT-Betrieb und Aufwand.

## Vorhanden

| Typ | Umsetzung | Hinweise |
|---|---|---|
| RDP | eingebettet (IronRDP) oder extern (mstsc / FreeRDP) | NLA/TLS, Zertifikatsprüfung (TOFU), dynamische Größe, Text-Zwischenablage (Windows); extern pro Sitzung oder über das Kontextmenü |
| SSH | eingebettet (eigenes Terminal) | Schlüssel aus Bibliothek, Agent (OpenSSH/Pageant), Jump-Host, Port-Weiterleitung, OTP, Hervorhebung |
| SFTP | eingebettet (Dateibrowser-Tab) | aus jeder SSH-Sitzung („Dateien“) oder Kontextmenü. Ohne SFTP-Subsystem automatisch Rückfall über die SSH-Shell („SCP“: `ls`/`cat` auf derselben Verbindung) |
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
| Container | eingebettet (Terminal über ConPTY) oder extern | `docker exec` / `kubectl exec` mit Kontext, Namespace, Container, Shell |
| Cloud-Shell | eingebettet (Terminal über ConPTY) oder extern | Azure Bastion (`az network bastion ssh`), AWS SSM (`aws ssm start-session`) |
| VPN vor der Sitzung | für alle Typen | rasdial, WireGuard, OpenVPN (bzw. `scutil`/`nmcli`); wartet bis zu 60 s |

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

## Kandidaten

| Typ | Nutzen | Umsetzung | Aufwand |
|---|---|---|---|
| **RDP-Gateway / RD Web** | Zugriff über RD-Gateway | Gateway-Feld in RDP-Sitzungen, Übergabe an mstsc/FreeRDP (`/g:`) | klein |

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
