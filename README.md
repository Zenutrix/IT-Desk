<p align="center">
  <img src="assets/branding/01_Logos/original/IT-Desk-horizontal-original-600.png" alt="IT-Desk" width="360">
</p>

**IT-Desk** ist ein quelloffener Remote-Connection-Manager für Windows, macOS und Linux: RDP-, SSH- und Web-Sitzungen in Ordnern organisieren, lokal in einer verschlüsselten `.itdesk`-Datei oder im Team über PostgreSQL bzw. Microsoft SQL Server – mit Offline-Cache und Synchronisation.

> Status: Phase 0 (Fundament). Noch nicht einsatzbereit.

## Technik

C# / .NET 10 · Avalonia 12 · Native AOT · Dapper · IronRDP · SSH.NET · NSec (libsodium)
Details: [docs/TECHSTACK.md](docs/TECHSTACK.md) · Vergleich: [docs/VERGLEICH-TECHSTACK.md](docs/VERGLEICH-TECHSTACK.md) · Messungen: [docs/MESSUNGEN.md](docs/MESSUNGEN.md)
Updates & Releases: [docs/RELEASES.md](docs/RELEASES.md) · Konzept: [docs/UPDATES.md](docs/UPDATES.md) · Sitzungstypen: [docs/SITZUNGSTYPEN.md](docs/SITZUNGSTYPEN.md)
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

## Funktionen (Stand 0.1)

**Neu in diesem Stand**

- **Startfenster** mit Logo und Ladebalken: zeigt die echten Schritte (Einstellungen, Verbinden, Einträge laden), bis das Hauptfenster bereit ist.
- **Rechtsklick-Menü im Baum** neu aufgebaut, mit Symbolen und Tastenkürzeln:
  - Neu: „Ordner öffnen (N Sitzungen)“ (ab 10 mit Rückfrage), „Mit anderen Zugangsdaten …“, Duplizieren, Umbenennen, „Verschieben nach …“, Alle erweitern/reduzieren (Strg+Plus/Minus).
  - Im Baum: Strg+B kopiert den Benutzernamen, Strg+Umschalt+B das Passwort.
  - Was zur Auswahl nicht passt, wird ausgeblendet.
- **Datenquellen:** Team-Datenbanken zeigen das Original-Logo von PostgreSQL bzw. SQL Server und einen Zustandspunkt (grün erreichbar, orange nicht erreichbar, grau wird geprüft). Nicht aktive Datenbanken werden alle 30 s ohne Anmeldung geprüft (nur TCP).
- **RDP und SSH** erscheinen als Abzeichen mit „RDP“ bzw. „SSH“ in der Typfarbe.
- Trennlinie zwischen Tab-Leiste und Sitzung.
- **Baum:** Einträge und Ordner per Drag & Drop verschieben; Mehrfachauswahl mit Strg- und Umschalt-Klick, dann gemeinsam öffnen, verschieben oder löschen.
- **Befehlsbausteine:** gespeicherte Befehle per Klick in SSH- und Konsolen-Tabs schicken (Schaltfläche „Bausteine“, verwalten unter Extras → Befehlsbausteine). Nur persönlich und unverschlüsselt in den lokalen Einstellungen, also ohne Passwörter.
- **Geteilte Ansicht:** Rechtsklick auf einen Tab → „Rechts daneben anzeigen“; zwei Sitzungen nebeneinander mit verschiebbarer Trennlinie.
- Terminal-Farbschema **„IT-Desk Schwarz“**.

- **RDP eingebettet in Tabs** (IronRDP):
  - Doppelklick bzw. „Verbinden“ öffnet die Sitzung im Tab; der Desktop passt sich der Tabgröße an (Display Control).
  - Anmeldung per NLA (CredSSP/NTLM) oder TLS; fehlende oder falsche Zugangsdaten werden abgefragt, auf Wunsch gespeichert.
  - Serverzertifikat wird geprüft: ein nicht vertrauenswürdiges (z. B. selbstsigniertes) Zertifikat einmal bestätigen, danach gemerkt; Warnung bei Änderung.
  - Tastatur über Scancodes (Layout des Servers, Umlaute, AltGr), Maus, Mausrad, Zeigerform vom Server.
  - Text-Zwischenablage in beide Richtungen (Windows).
  - Strg+Tab bleibt beim Tabwechsel; Strg+Alt+Ende oder der Knopf „Strg+Alt+Entf“ senden Strg+Alt+Entf.
  - Extern über mstsc/FreeRDP weiterhin möglich: pro Sitzung („Extern starten“) oder über das Kontextmenü.
- **RDP-Erweiterungen** (Abschnitt „RDP“ im Sitzungseditor):
  - Kerberos (Negotiate) mit automatischem Rückfall auf NTLM; Umleitungen des Verbindungsbrokers werden verfolgt.
  - HiDPI: der Skalierungsfaktor geht an den Server, das Bild ist gestochen scharf.
  - Ton (lokal, auf dem Server oder aus), lokale Laufwerke und Smartcards (Windows).
  - Windows-Taste und Alt+Tab an den Server (Windows, pro Sitzung einschaltbar), Pause-Taste.
  - RD-Gateway, Drucker und mehrere Monitore starten automatisch extern über mstsc/FreeRDP; ebenso alles, was eingebettet nicht geht (Details in [docs/SITZUNGSTYPEN.md](docs/SITZUNGSTYPEN.md)).
- **Team-Server – PostgreSQL oder Microsoft SQL Server** mit lokaler Kopie für den Offline-Betrieb:
  - Unterstützt: PostgreSQL 14 bis 18 sowie SQL Server 2016 SP1 bis 2025 (auch Express), jeweils unter Windows, Linux oder in Docker.
  - Datei → Team-Server hinzufügen … / Team-Server einrichten …; der Assistent richtet eine leere Datenbank ein (Schema, Rollen, erster Administrator) oder erzeugt ein SQL-Skript für den DBA.
  - Ende-zu-Ende-verschlüsselt: eigenes Schlüsselpaar pro Benutzer, gemeinsamer Team-Schlüssel; der Server sieht keine Inhalte.
  - Eigenes Datenbank-Konto pro Benutzer, Rollen Nur lesen / Bearbeiten / Administrator, serverseitig über Row-Level-Security durchgesetzt (Extras → Benutzer & Rechte oder Werkzeugleiste → Administration → Benutzer).
  - Änderungen anderer erscheinen sofort; gleichzeitige Änderungen werden erkannt.
  - Entfernen eines Benutzers erneuert den Team-Schlüssel; ältere Programmversionen werden serverseitig ausgesperrt.
  - Ohne Server weiterarbeiten: verschlüsselte lokale Kopie, Änderungen werden nach dem Wiederverbinden übertragen; bei gleichzeitigen Änderungen an einer Sitzung bleibt die eigene Fassung als Konflikt-Kopie erhalten.
  - Anleitungen: [PostgreSQL](docs/SERVER-SETUP.md) · [SQL Server](docs/SQLSERVER-SETUP.md).
- **Lostippen im Baum**:
  - Ordner oder Eintrag markieren und lostippen, z. B. „Inter“, springt zum passenden Eintrag (auch in zugeklappten Ordnern).
  - Erneutes Drücken desselben Buchstabens springt weiter.
  - Esc bricht ab.
- **Passwort-Generator** im Sitzungseditor: Länge, Zeichengruppen, ohne verwechselbare Zeichen, Stärkeanzeige.
- **Einmalcodes (OTP/TOTP)** pro Sitzung:
  - Geheimnis als `otpauth://`-Link oder Base32 eingeben; wird getrennt verschlüsselt gespeichert.
  - „Einmalcode kopieren“ in Befehlsleiste und Kontextmenü.
  - SSH-Rückfragen nach dem Code werden automatisch beantwortet.
- **VNC, TeamViewer, AnyDesk** als Sitzungstypen. Sie starten die installierten Clients, Passwörter nie über die Kommandozeile.
- **Weitere Eintragstypen** (Übersicht: [docs/SITZUNGSTYPEN.md](docs/SITZUNGSTYPEN.md)):
  - Im Terminal-Tab: Telnet (eigener Client, Auto-Login mit Klartext-Warnung), serielle Konsole (Baudrate, Parität, Flusssteuerung pro Sitzung), Container (`docker`/`kubectl exec`), Azure Bastion und AWS SSM, iDRAC/iLO-SOL.
  - Weboberflächen eingebettet im Tab (WebView2, Windows) mit Zugangsdaten-Vorbelegung – pro Sitzung auch im Standardbrowser; dazu VM-Konsolen (Proxmox, ESXi, Hyper-V) und iDRAC/iLO/IPMI.
  - Dateibrowser auch für FTP/FTPS; SSH-Server ohne SFTP über die Shell (SCP-Rückfall).
  - Zugangsdaten ohne Verbindung und Dokumente (Markdown) direkt in der Datei.
  - Extern: PowerShell-Remoting, Mosh, Datenbank-Clients (SSMS, psql, DBeaver …), Windows-Freigaben, RustDesk, Splashtop, Chrome Remote Desktop, X2Go, NoMachine, Citrix, WinBox (MikroTik).
  - Pro Sitzung „vorher VPN verbinden“ (rasdial, WireGuard, OpenVPN).
- **SSH für Fortgeschrittene**:
  - Schlüsselbibliothek in der Datenquelle für alle Benutzer (Extras → SSH-Schlüssel: importieren, einfügen, Ed25519 erzeugen, öffentlichen Schlüssel kopieren).
  - Pro Sitzung zusätzlich eine Schlüsseldatei auf dem Rechner (OpenSSH, PEM, PuTTY-PPK; Ed25519, ECDSA, RSA). Die Passphrase wird beim Verbinden abgefragt und nur bis zum Programmende gemerkt.
  - SSH-Agent: unter Windows OpenSSH-Agent und Pageant (oder eine Named Pipe aus `SSH_AUTH_SOCK`), unter macOS/Linux `SSH_AUTH_SOCK`.
  - Jump-Hosts: einer oder mehrere hintereinander (wie ProxyJump), als Verweis auf eine andere SSH-Sitzung oder direkt als `benutzer@host:port`. Jump-Hosts der gewählten Sitzungen werden mitgenommen.
  - Port-Weiterleitungen: lokal, entfernt und dynamisch (SOCKS). Der Tab zeigt den Zustand jeder Weiterleitung; weitere lassen sich während der Sitzung im OpenSSH-Stil starten (`-L 8080:intern:80`, `-D 1080`).
- **SFTP-Dateibrowser** als Tab:
  - Öffnen über „Dateien“ im SSH-Tab oder über das Kontextmenü.
  - Hoch- und Herunterladen (auch per Drag & Drop), ganze Ordner hoch- und herunterladen, Ordner anlegen, umbenennen, löschen, Rechte ändern (chmod).
- **Terminal-Einstellungen** (Extras): Schriftart, Größe, zwölf Farbschemata (hell und dunkel), Cursorform und Blinken, Verlauf, Glocke (Aufblinken/Ton), Kopieren beim Markieren; mit Live-Vorschau.
  - Pro Sitzung abweichend einstellbar (Sitzung bearbeiten → SSH → Terminal); jede Angabe einzeln oder „wie global“.
- **Syntax-Hervorhebung** (Extras → Syntax-Hervorhebung):
  - Regelsets „Für alle“ liegen in der Datenquelle, „Persönlich“ nur lokal.
  - Ein Set ist Standard; pro SSH-Sitzung wählbar: Standard, Keine oder ein bestimmtes Set.
  - Auch pro Ordner: Sitzungen mit „Standard“ übernehmen das Set des nächsten Ordners darüber (z. B. ein Switch-Set für den Ordner „Netzwerk“).
  - Vorlagen für Netzwerkgeräte und Linux-Logs.
- **Updates**:
  - Signierte Release-Manifeste (Ed25519), Hintergrund-Download mit SHA-256-Prüfung, Installation beim Beenden.
  - Kanäle Stabil und Beta, Richtlinie für verwaltete Umgebungen.
- **Datenformat 2**:
  - Ältere Dateien werden nach dem Entsperren automatisch umgestellt; vorher wird `Datei.itdesk.v1.bak` angelegt.
  - Ältere Programmversionen öffnen die neue Datei nicht.

**Bisher**

- `.itdesk`-Datei anlegen/öffnen, Master-Passwort, vollständig verschlüsselt, Sperren (Strg+L)
- Ordnerbaum mit Unterordnern, Sitzungen vom Typ RDP, SSH und Web; anlegen, bearbeiten, verschieben, löschen
- Suche über Name, Host, URL, Benutzer, Beschreibung (Strg+K)
- Optional: Anmeldung mit zweitem Faktor beim Öffnen (Code aus einer Authenticator-App, Wiederherstellungscodes; Extras → Anmeldung mit zweitem Faktor)
- Wake-on-LAN und „Netzwerk prüfen“ (Ping, Port, Traceroute) im Kontextmenü; Eintragstyp „Zertifikat“ mit Ablaufdatum
- Übersichtsseite mit Kennzahlen, Verteilung nach Typ und zuletzt geänderten Einträgen (Datenquelle oder Ordner); Detailansicht mit Kopieren-Buttons; Passwort anzeigen/kopieren (Zwischenablage wird nach 30 s geleert)
- **SSH eingebettet in Tabs**: eigenes xterm-kompatibles Terminal (256 Farben/Truecolor, UTF-8, vim/top/htop, Maus, Scrollback, Markieren & Kopieren), Host-Schlüssel-Prüfung mit Warnung bei Änderung, Anmeldung per Passwort, Rückfrage (z. B. Einmalcode) oder Schlüssel aus `~/.ssh`
- RDP extern über mstsc bzw. FreeRDP mit hinterlegten Zugangsdaten (jetzt optional, siehe oben), Web im Standardbrowser, SSH optional im System-Terminal
- Mehrere Datenquellen (lokale Dateien, PostgreSQL- und SQL-Server) unter Datei → Datenquellen einrichten und oben in der Navigation umschalten; beim Start öffnet die zuletzt verwendete
- Einrichtungsassistent beim ersten Start: Datenquelle wählen (Lokal, PostgreSQL, SQL Server), dann Datei anlegen/öffnen bzw. Datenbank einrichten oder verbinden – mit unterstützten Versionen und Link zur Anleitung
- Passwort auf Wunsch auf dem Gerät merken (Windows: mit dem Windows-Konto verschlüsselt, DPAPI) – dann öffnet die Datenquelle ohne Eingabe; „Sperren“ fragt trotzdem
- Favoriten, helles/dunkles Design
- Eigene Symbole und Farben für Ordner und Sitzungen (Standard nach Typ), Anzeige des Verbindungszustands der Datenquelle (Lokal / Online / Offline)

### Terminal-Tastenkürzel

| Kürzel | Aktion |
|---|---|
| Maus ziehen · Doppelklick (Wort) · Dreifachklick (Zeile) | Markieren (bei Programmen mit Mausbedienung mit Umschalt) |
| Strg+C mit Markierung · Rechtsklick mit Markierung · Strg+Umschalt+C · Strg+Einfg | Kopieren |
| Strg+V · Rechtsklick ohne Markierung · Strg+Umschalt+V · Umschalt+Einfg · mittlere Maustaste | Einfügen |
| Umschalt+Rechtsklick · Menütaste | Terminal-Menü |
| Umschalt+Bild↑/↓ · Mausrad | Scrollback |
| Strg+Mausrad | Schriftgröße |
| Strg+Tab / Strg+Umschalt+Tab | Tab wechseln |
| Enter (nach Verbindungsende) | Erneut verbinden |

Im RDP-Tab gehen alle Tasten an den Server – außer Strg+Tab / Strg+Umschalt+Tab (Tab wechseln). Strg+Alt+Ende sendet Strg+Alt+Entf, Enter nach Verbindungsende verbindet erneut. Windows-Taste und Alt+Tab gehen nur an den Server, wenn das in der Sitzung („RDP“ → „Windows-Taste und Alt+Tab an den Server senden“) eingeschaltet ist.

Bekannte Host-Schlüssel und bestätigte RDP-Zertifikate liegen in `%APPDATA%\IT-Desk\known_hosts.json` (macOS/Linux: `~/.config/IT-Desk/`).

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
