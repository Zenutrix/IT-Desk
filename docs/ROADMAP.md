# Roadmap

Was IT-Desk heute kann, was offen ist und was als Nächstes geplant ist. Stand: 4. Dezember 2026.
Technische Hintergründe stehen in [TECHSTACK.md](TECHSTACK.md), die Sitzungstypen im Detail in [SITZUNGSTYPEN.md](SITZUNGSTYPEN.md).

---

## Umgesetzt

### Datenquellen und Team

- **Lokale `.itdesk`-Datei:** vollständig verschlüsselt (Argon2id + XChaCha20-Poly1305).
- **Team-Server mit PostgreSQL 14–18 oder SQL Server 2016 SP1–2025:**
  - Ende-zu-Ende-verschlüsselt.
  - Eigenes Konto pro Benutzer, Rollen Nur lesen / Bearbeiten / Administrator.
  - **Ordnerberechtigungen**, serverseitig durchgesetzt.
  - **Protokoll-Ansicht** für Administratoren, manipulationssicher über eine Hash-Kette (Prüfung beim Öffnen).
  - Lokale Kopie für den Offline-Betrieb mit Abgleich und Konflikt-Kopien.
- **Startassistent:** Datenquelle wählen (Lokal, PostgreSQL, SQL Server). Datenbank in einem Schritt einrichten oder ein Skript für den DBA erzeugen.
- Mehrere Datenquellen gleichzeitig mit Umschalter. Passwort auf Wunsch gemerkt (Windows: DPAPI).

### Bedienung

- Startfenster mit Ladebalken.
- RDM-artiges Kontextmenü im Baum: Ordner öffnen, mit anderen Zugangsdaten, Duplizieren, Umbenennen, Verschieben, alle erweitern/reduzieren.
- Zustandspunkt und Original-Logos für Team-Datenbanken, RDP/SSH-Abzeichen.
- Drag & Drop und Mehrfachauswahl im Baum.
- Persönliche Befehlsbausteine für SSH- und Konsolen-Tabs.
- Geteilte Ansicht mit zwei Tabs nebeneinander, Terminal-Schema „IT-Desk Schwarz“.
- Übersichtsseite mit Kennzahlen (Einträge, Ordner, Favoriten, offene Sitzungen), Verteilung nach Typ und zuletzt geänderten Einträgen – für die ganze Datenquelle oder einen Ordner.
- Gruppe „Administration“ in der Werkzeugleiste (Benutzer, Protokoll), nur für Administratoren einer Team-Datenbank.
- Optionale Anmeldung mit zweitem Faktor beim Öffnen (Authenticator-App, Wiederherstellungscodes; Windows). Gemerkte Passwörter sind daran gebunden.
- Wake-on-LAN und Netzwerkprüfung (Ping, Port, Traceroute) im Kontextmenü.

### Sitzungen

- **RDP eingebettet** (IronRDP):
  - NLA mit Kerberos oder NTLM, Verbindungsbroker, HiDPI.
  - Windows-Taste und Alt+Tab, Ton, Laufwerke, Smartcard.
  - Was IronRDP nicht kann, z. B. RD-Gateway, Drucker oder mehrere Monitore, startet automatisch extern über mstsc oder FreeRDP.
- **SSH eingebettet** mit eigenem Terminal:
  - Schlüsselbibliothek, Agent, Jump-Host-Ketten.
  - Port-Weiterleitungen mit Status, SFTP-Dateibrowser.
  - Terminal-Darstellung pro Sitzung, Hervorhebungsregeln.
- **Web eingebettet** (WebView2 unter Windows) mit Vorbelegung der Zugangsdaten, sonst Standardbrowser.
- **Terminal-Typen:** Telnet, serielle Konsole (COM/USB), PowerShell/WinRM, kubectl/docker exec.
- **Dateibrowser:** SFTP mit SCP-Rückfall, FTP/FTPS, Ordner hoch- und herunterladen.
- **Weitere Typen:**
  - Fernwartung: VNC, TeamViewer, AnyDesk, Splashtop, RustDesk, Chrome Remote Desktop, X2Go, NoMachine, Citrix, WinBox (MikroTik).
  - Zertifikate mit Ablaufdatum und Fingerabdruck.
  - SSH: ältere Verfahren pro Sitzung zuschaltbar (inkl. `hmac-md5` und `ssh-dss`).
  - Infrastruktur: iDRAC/iLO/IPMI, Proxmox, ESXi, Hyper-V.
  - Werkzeuge: Datenbank-Werkzeuge, SMB-Freigaben, Mosh, Azure Bastion, AWS SSM.
  - Ohne Verbindung: Zugangsdaten, Dokumente (Markdown).
- **VPN vor der Sitzung**, Einmalcodes (TOTP), Passwort-Generator.

### Auslieferung

- Signiertes Update-Manifest.
- Velopack-Installer für Windows: pro Benutzer, Delta-Updates, Rückfall.
- Versionssperre für Team-Datenbanken mit Update-Aufforderung.
- CI mit Tests und Performance-Budget.

---

## Offen

### Hohe Priorität

| Punkt | Warum offen / nächster Schritt |
|---|---|
| **Test der Oberfläche** | RDP gegen echte Server (Kerberos, Gateway, Broker), Ordnerberechtigungen und Protokoll, SSH-Agent und Jump-Hosts, alle neuen Eintragstypen, Web-Tab, Installer-Update von Ende zu Ende. Macht der Benutzer selbst. |
| **Installationsgröße** | 81 MiB statt der geplanten < 60 MiB. Haupttreiber: das Programm selbst (48 MB), die RDP-Bibliothek (9 MB) und die Grafikbibliotheken (16 MB). Mögliche Wege: Treiber nur bei Bedarf laden, Trimmen prüfen, Budget neu festlegen. Die CI prüft vorerst auf < 85 MiB. |
| **Authenticode-Signatur** | Damit Windows SmartScreen den Installer nicht blockiert. Braucht ein Code-Signing-Zertifikat. |

### Mittlere Priorität

| Punkt | Warum offen / nächster Schritt |
|---|---|
| SQL Server mit Windows-/AD-Anmeldung | Der persönliche Schlüssel jedes Benutzers ist mit seinem Datenbank-Passwort geschützt. Bei Windows-Anmeldung fehlt dieses Passwort. Lösungsweg (eigenes Schlüssel-Passwort oder DPAPI-gebundener Schlüssel) ist in [SQLSERVER-SETUP.md](SQLSERVER-SETUP.md) beschrieben. |
| Offline-Kopie nur lesend bei zu alter Version | Heute öffnet IT-Desk die Kopie dann gar nicht. |
| Velopack für macOS und Linux, MSI für Verteilung per Gruppenrichtlinie | Windows-Installer ist fertig. |
| SSH-Agent-Weiterleitung (`ssh -A`) | SSH.NET hat dafür keine öffentliche Schnittstelle. Braucht einen Beitrag zu SSH.NET oder eine eigene Kanal-Implementierung. |
| Externes SSH-Terminal mit Jump-Hosts und Weiterleitungen | Heute werden nur Host, Port und Benutzer übergeben. |
| RDP: Umleitung nur mit Routing-Token | IronRDP kann das Token nicht mitsenden. Diese Fälle starten extern. |

### Niedrige Priorität / bei Bedarf

| Punkt | Bemerkung |
|---|---|
| RDP-Zwischenablage auf macOS/Linux | IronRDP liefert nur ein Windows-Backend. Extern über FreeRDP möglich. |
| RDP-Drucker und mehrere Monitore eingebettet | IronRDP unterstützt es nicht. Extern möglich. |
| SFTP: abgebrochene Übertragungen fortsetzen, Warteschlange | |
| Rechte ändern über SCP-Rückfall und FTP | Heute nur über SFTP. |
| Dokument-Anhänge | Heute nur Text. Braucht ein eigenes Speicherformat in allen Datenquellen. |
| Web und Konsole eingebettet auf macOS/Linux | WebView2 und ConPTY gibt es nur unter Windows. Dort öffnen Standardbrowser bzw. externes Terminal. |
| Plugin-Schnittstelle | Für eigene Sitzungstypen und Integrationen. |
| GPU-Rendering mit weniger RAM | Mit GPU 143 MB im Leerlauf, davon ~95 MB Grafiktreiber. Standard bleibt Software-Rendering (47 MB). |

### Bewusst nicht geplant

- Import aus RDM, Royal TS oder mRemoteNG.
- Web- oder Electron-Oberfläche.
