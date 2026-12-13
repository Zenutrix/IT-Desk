# Roadmap

Was IT-Desk heute kann, was offen ist und was als Nächstes geplant ist. Stand: 9. Dezember 2026.
Technische Hintergründe stehen in [TECHSTACK.md](TECHSTACK.md), die Sitzungstypen im Detail in [SITZUNGSTYPEN.md](SITZUNGSTYPEN.md).

---

## Umgesetzt

### Datenquellen und Team

- **Lokale `.itdesk`-Datei:** vollständig verschlüsselt (Argon2id + XChaCha20-Poly1305).
- **Team-Server mit PostgreSQL 14–18 oder SQL Server 2016 SP1–2025:**
  - Ende-zu-Ende-verschlüsselt.
  - Eigenes Konto pro Benutzer, Rollen Nur lesen / Bearbeiten / Administrator.
  - **Ordnerberechtigungen** mit Gruppen, serverseitig durchgesetzt; zentrales, geführtes Berechtigungsfenster.
  - **Geführte Einrichtung und Datenbank-Updates:** Assistent in Schritten, ausgelassene Updates werden schrittweise nachgeholt, ein älteres Programm verändert eine neuere Datenbank nie.
  - **Offline arbeiten auf Wunsch**, Höchstalter der Offline-Kopie als Team-Richtlinie, Sicherungen nur für Administratoren und nur online, protokolliert und gemeldet.
  - **Protokoll-Ansicht** für Administratoren, manipulationssicher über eine Hash-Kette (Prüfung beim Öffnen).
  - Lokale Kopie für den Offline-Betrieb mit Abgleich und Konflikt-Kopien.
  - **Schutz vor untergeschobenen Schlüsseln:** persönlicher Signaturschlüssel pro Benutzer, signiertes Administrator-Log,
    signierte Schlüsselkette und bestätigte öffentliche Schlüssel. Neue Administratoren werden per Fingerabdruck bestätigt.
- **Startassistent** (auch unter Datenquelle → Hinzufügen): Datenquelle wählen (Lokal, PostgreSQL, SQL Server). Datenbank einrichten oder ein Skript für den DBA erzeugen.
- **Einrichtungsskript für Debian/Ubuntu** (`tools/server-setup`): Datenbank in Docker mit TLS, Firewall, SSH-Absicherung, Updates und täglicher Sicherung.
- Mehrere Datenquellen gleichzeitig mit Umschalter. Passwort auf Wunsch gemerkt (Windows: DPAPI).

### Bedienung

- Startfenster mit flüssig laufendem Ladebalken, Version und „by Schoepf-Tirol“.
- RDM-artiges Kontextmenü im Baum: Ordner öffnen, mit anderen Zugangsdaten, Duplizieren, Umbenennen, Verschieben, alle erweitern/reduzieren.
- Zustandspunkt und Original-Logos für Team-Datenbanken, RDP/SSH-Abzeichen.
- Drag & Drop und Mehrfachauswahl im Baum.
- Persönliche Befehlsbausteine für SSH- und Konsolen-Tabs.
- Geteilte Ansicht mit zwei Tabs nebeneinander, Terminal-Schema „IT-Desk Schwarz“.
- Übersichtsseite mit Kennzahlen (Einträge, Ordner, Favoriten, offene Sitzungen), Verteilung nach Typ und zuletzt geänderten Einträgen – für die ganze Datenquelle oder einen Ordner.
- Gruppe „Administration“ in der Werkzeugleiste (Benutzer, Protokoll), nur für Administratoren einer Team-Datenbank.
- Optionale Anmeldung mit zweitem Faktor beim Öffnen (Authenticator-App, Wiederherstellungscodes; Windows). Gemerkte Passwörter sind daran gebunden.
- Sicherheitsschlüssel (YubiKey, FIDO2) als zweiter Faktor unter Windows.
- Backup-Dienst für Linux und Windows mit Weboberfläche, Zeitplänen und Zielen Ordner/SFTP/FTP; Fehler sieht das ganze Team.
- Einrichtungsskript in Ubuntu 24.04 und Debian 12 getestet (TLS, Firewall, Sicherung und Rücksicherung, Integrationstests gegen den gehärteten Server).
- Wake-on-LAN und Netzwerkprüfung (Ping, Port, Traceroute) im Kontextmenü.
- Einmalcode (OTP) in der Übersicht: verborgen wie das Passwort, aufgedeckt mit Restzeit.
- Pro Eintrag wählbar, ob er eingebettet im Tab oder extern startet (RDP, Web, WinBox, SSH, Container, Cloud-Shell, Datenbank-Clients).
- Herstellerlogos für Sitzungstypen, kompakte Symbole im Baum.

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
- CI mit Tests und Performance-Budget. Zusätzlich unter Linux: ganze Solution, alle Tests gegen PostgreSQL 17 und
  SQL Server 2022 in Docker (Passwörter pro Lauf zufällig), Lasttests mit 10.000 Sitzungen.
- Backup-Dienst im Release-Workflow (Windows und Linux, Programm plus Installationsskript).
- Gebündeltes Übertragen zum Team-Server beim Einspielen einer Sicherung und beim RDM-Import (`IDeferredSync`):
  10.000 Sitzungen in 37 s (PostgreSQL) bzw. 43 s (SQL Server) statt 3,5 bzw. 5,5 min.
- Erste Beta (0.1.0-beta.1) mit Lizenz, Installer, README und Website.

### Import und Erweiterungen

- Import aus RDM (`.rdm`-Export ohne Hauptschlüssel) mit Vorschau, Ampel und Problembericht; Übernahme erst nach Bestätigung in einen neuen Ordner.
- Plugins, Stufe 1: Manifeste für neue Sitzungstypen (Felder, Programmaufruf ohne Shell, Passwort nur über Umgebung oder Zwischenablage, Aktivierung per SHA-256). Siehe [PLUGINS.md](PLUGINS.md).

---

## Offen

### Hohe Priorität

| Punkt | Warum offen / nächster Schritt |
|---|---|
| **Test der Oberfläche** | RDP gegen echte Server (Kerberos, Gateway, Broker), Ordnerberechtigungen und Protokoll, SSH-Agent und Jump-Hosts, alle neuen Eintragstypen, Web-Tab, Installer-Update von Ende zu Ende. Macht der Benutzer selbst. |
| **RDM-Import an echten Exporten testen** | Mit einem großen echten Export (über 2800 Einträge, Passwörter aus dem CSV-Export) geprüft. Weitere RDM-Typen ergänzen, sobald Exporte sie enthalten. |
| **Eingebaute Typen als Module** | Plugins bringen neue Typen ohne Codeänderung. Die eingebauten Typen sind noch über mehrere Dateien verteilt; nach und nach in je ein Modul (Felder, Prüfung, Start) zusammenziehen. |
| **Website veröffentlichen** | Inhalt steht (inkl. quantensicherer Verschlüsselung, Abdocken, RDM-Import mit CSV). Hochladen und Search Console macht der Benutzer, siehe `website/VERÖFFENTLICHUNG.txt`. |
| **YubiKey mit echter Hardware testen** | FIDO2 über die Windows-WebAuthn-Schnittstelle ist gebaut und mit einem nachgebildeten Schlüssel getestet. Mit einem echten YubiKey prüfen (Hinzufügen, Entsperren, Abbrechen). macOS und Linux fehlen noch. |
| **Backup-Dienst: FTPS-Test** | Dienst ist im Release. Fehlt noch ein Test gegen einen echten FTPS-Server. |
| **Authenticode-Signatur** | Damit Windows SmartScreen den Installer nicht blockiert. Braucht ein Code-Signing-Zertifikat. |

### Mittlere Priorität

| Punkt | Warum offen / nächster Schritt |
|---|---|
| SQL Server mit Windows-/AD-Anmeldung | Der persönliche Schlüssel jedes Benutzers ist mit seinem Datenbank-Passwort geschützt. Bei Windows-Anmeldung fehlt dieses Passwort. Lösungsweg (eigenes Schlüssel-Passwort oder DPAPI-gebundener Schlüssel) ist in [SQLSERVER-SETUP.md](SQLSERVER-SETUP.md) beschrieben. |
| Velopack für macOS und Linux, MSI für Verteilung per Gruppenrichtlinie | Windows-Installer ist fertig. |
| SSH-Agent-Weiterleitung im eingebetteten Terminal | SSH.NET hat dafür keine öffentliche Schnittstelle. Sitzungen mit `ssh -A` starten deshalb im externen Terminal. |
| RDP: Umleitung nur mit Routing-Token | IronRDP 2026.12 kann das Token weiterhin nicht mitsenden (keine Einstellung dafür). Diese Fälle starten automatisch extern über mstsc bzw. FreeRDP. |

### Niedrige Priorität / bei Bedarf

| Punkt | Bemerkung |
|---|---|
| RDP-Zwischenablage auf macOS/Linux | IronRDP liefert nur ein Windows-Backend. Extern über FreeRDP möglich. |
| RDP-Drucker und mehrere Monitore eingebettet | IronRDP unterstützt es nicht. Extern möglich. |
| Web und Konsole eingebettet auf macOS/Linux | WebView2 und ConPTY gibt es nur unter Windows. Dort öffnen Standardbrowser bzw. externes Terminal. |
| Plugins, Stufe 2: Plugin-Programme | Eigene Programme in beliebiger Sprache, die über ein festes Protokoll (JSON über stdin/stdout) mit IT-Desk reden. Braucht Freigabe- und Signaturkonzept. Native AOT erlaubt keine nachgeladenen .NET-DLLs. |
| Verschlüsselte RDM-Exporte (Hauptschlüssel) | Nicht geplant: Von Devolutions wird nichts übernommen. Passwörter kommen über den CSV-Export von RDM. |
| GPU-Rendering mit weniger RAM | GPU-Rendering ist Standard (Windows: ANGLE/Direct3D, macOS: Metal, Linux: EGL/GLX; Software nur als Rückfall). Der Grafiktreiber belegt davon ~95 MB, das liegt nicht in unserer Hand. |

### Leitlinie Größe und Ressourcen

Die Installationsgröße ist zweitrangig (heute 81 MiB, die CI prüft auf < 85 MiB; die Grenze darf bei Bedarf steigen).
Wichtig sind wenig RAM- und CPU-Verbrauch und ein schneller Start.

### Bewusst nicht geplant

- Import aus Royal TS oder mRemoteNG.
- Web- oder Electron-Oberfläche.
