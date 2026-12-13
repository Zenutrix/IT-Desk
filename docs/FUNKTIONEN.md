# IT-Desk – Funktionen im Detail

Kurzfassung und Screenshots: [README](../README.md).


**Neu in diesem Stand**

- **Import aus Remote Desktop Manager** (Datenquelle → Importieren):
  - Liest eine RDM-Exportdatei ohne Hauptschlüssel. Nichts wird geschrieben, bevor du „Übernehmen“ klickst.
  - Die Vorschau zeigt jeden Eintrag mit Ampel (vollständig, teilweise, übersprungen) und allen Problemen im Klartext: nicht unterstützte Typen, ungültige Hosts, nicht übernommene Einstellungen, mögliche Duplikate (gleicher Name und Host).
  - „Nur Probleme“ blendet alle vollständig übernehmbaren Einträge aus, sodass nur übersprungene, teilweise übernommene und mögliche Duplikate übrig bleiben. RDM-Add-ons wie WinBox werden erkannt, ebenso iLO (als iDRAC/iLO/IPMI), serielle Verbindungen und SFTP/SCP-Einträge (als SSH-Sitzung).
  - Reine Darstellungs-Einstellungen von RDM (Symbole, Tastatur-Hook, Schriften, Inventardaten) gelten nicht als Problem.
  - Passwörter: RDM speichert sie in der .rdm verschlüsselt. Über „Passwörter aus CSV laden“ kommen sie aus dem CSV-Export von RDM (Datei → Exportieren → Export vault (.csv), ZIP mit 7-Zip entpacken). Zuordnung über die RDM-ID, sonst nur bei eindeutigem Ordner und Namen. Gespeichert wird nur in IT-Desks eigener Verschlüsselung.
  - Wahlweise mit oder ohne die Ordnerstruktur aus RDM.
  - Übernommen wird in einen neuen Ordner „RDM-Import <Datum>“ mit der Ordnerstruktur aus RDM. Bestehende Einträge werden nie überschrieben.
  - Sicherheit: Befehle, Skripte, Makros und Ereignisse werden nie übernommen. Von RDM verschlüsselte Passwörter („SafePassword“) werden nicht entschlüsselt. Werte nicht übernommener Felder erscheinen nicht im Bericht, nur ihre Namen. Keine DTDs, keine externen Verweise, höchstens 50 MB.
  - „Bericht kopieren“ legt alle Probleme als Text in die Zwischenablage, ohne Passwörter.
- **Plugins, Stufe 1** (Werkzeuge → Plugins): neue Sitzungstypen als JSON-Manifest, also Felder plus Programmaufruf ohne Shell. Ein Plugin wirkt erst nach Aktivierung und ist wieder aus, sobald sich die Datei ändert. Aufbau und Regeln: [PLUGINS.md](PLUGINS.md).
- **Startfenster** mit Logo und Ladebalken: zeigt die echten Schritte (Einstellungen, Verbinden, Einträge laden), bis das Hauptfenster bereit ist.
- **Befehlsleiste mit Reitern** statt Klappmenüs: Start, Datenquelle, Sitzung, Team (nur mit Team-Server), Werkzeuge, Hilfe. Ein Klick auf den Reiter wechselt die Leiste darunter, Alt+S/D/I/T/W/H ebenso. Die Leiste gibt es weiterhin in Standard und Schmal.
- **Rechtsklick-Menü im Baum** neu aufgebaut, mit Symbolen und Tastenkürzeln:
  - Neu: „Ordner öffnen (N Sitzungen)“ (ab 10 mit Rückfrage), „Mit anderen Zugangsdaten …“, Duplizieren, Umbenennen, „Verschieben nach …“, Alle erweitern/reduzieren (Strg+Plus/Minus).
  - Im Baum: Strg+B kopiert den Benutzernamen, Strg+Umschalt+B das Passwort.
  - Was zur Auswahl nicht passt, wird ausgeblendet.
- **Datenquellen:** Team-Datenbanken zeigen das Original-Logo von PostgreSQL bzw. SQL Server und einen Zustandspunkt (grün erreichbar, orange nicht erreichbar, grau wird geprüft). Nicht aktive Datenbanken werden alle 30 s ohne Anmeldung geprüft (nur TCP).
- **RDP und SSH** erscheinen als Abzeichen mit „RDP“ bzw. „SSH“ in der Typfarbe.
- Trennlinie zwischen Tab-Leiste und Sitzung.
- **Baum:** Einträge und Ordner per Drag & Drop verschieben; Mehrfachauswahl mit Strg- und Umschalt-Klick, dann gemeinsam öffnen, verschieben oder löschen.
- **Befehlsbausteine:** gespeicherte Befehle per Klick in SSH- und Konsolen-Tabs schicken (Schaltfläche „Bausteine“, verwalten unter Werkzeuge → Befehlsbausteine). Nur persönlich und unverschlüsselt in den lokalen Einstellungen, also ohne Passwörter.
  - **Katalog** mit über 100 fertigen Bausteinen für Linux, Debian/Ubuntu, RHEL, Windows/PowerShell, Cisco IOS, Aruba AOS-CX, Juniper, MikroTik, FortiGate, Docker, Kubernetes und Netzwerk-Diagnose. Du hakst an, was du sehen willst. Befehle, die etwas ändern, neu starten oder Platzhalter wie `<host>` haben, werden nur eingetippt; Enter drückst du selbst.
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
  - RD-Gateway, Drucker und mehrere Monitore starten automatisch extern über mstsc/FreeRDP; ebenso alles, was eingebettet nicht geht (Details in [docs/SITZUNGSTYPEN.md](SITZUNGSTYPEN.md)).
- **Team-Server – PostgreSQL oder Microsoft SQL Server** mit lokaler Kopie für den Offline-Betrieb:
  - Unterstützt: PostgreSQL 14 bis 18 sowie SQL Server 2016 SP1 bis 2025 (auch Express), jeweils unter Windows, Linux oder in Docker.
  - Bewusst offline arbeiten (Datenquelle → Offline arbeiten oder Klick auf „Online“ unten in der Statusleiste; ein weiterer Klick geht wieder online) und einstellbares Höchstalter der Offline-Kopie (Team → Richtlinien); danach löscht IT-Desk die Kopie auf dem Gerät.
  - Sicherungen der Team-Datenbank nur für Administratoren und nur online; jede Sicherung wird protokolliert und den anderen Administratoren gemeldet.
  - Backup-Dienst auf dem Server (Linux oder Windows, siehe [Wiki](wiki/Backup-Dienst.md)): Sicherung nach Zeitplan in Ordner,
    SFTP oder FTP. Schlägt sie fehl oder bleibt sie aus, zeigt IT-Desk das allen im Team einmal an.
  - Datenquelle → Hinzufügen führt durch alles: Datei oder Team-Server, neu anlegen oder vorhandene verbinden. Der Assistent richtet eine leere Datenbank ein (Schema, Rollen, erster Administrator), aktualisiert sie nach Programm-Updates schrittweise oder erzeugt ein SQL-Skript für den DBA.
  - Ohne Zertifikate verteilen: Der **Verbindungscode** (`itdesk://verbinden?…`, vom Einrichtungsskript oder als Einladung aus Team → Benutzer & Rechte) enthält Server, Port und den Fingerabdruck des Server-Zertifikats. Ohne Code zeigt IT-Desk den Fingerabdruck und fragt zweimal nach, bevor es ihm vertraut. Ein geändertes Zertifikat blockiert die Verbindung mit Warnung, auch im Offline-Wechsel.
  - Ende-zu-Ende-verschlüsselt: eigenes Schlüsselpaar pro Benutzer, gemeinsamer Team-Schlüssel; der Server sieht keine Inhalte und auch nicht das Passwort (das Datenbank-Login bekommt ein daraus abgeleitetes).
  - Schutz vor untergeschobenen Schlüsseln: Administratoren unterschreiben Schlüsselkette und öffentliche Schlüssel mit ihrem persönlichen Signaturschlüssel; ein ausgetauschter Team-Schlüssel wird erkannt und abgelehnt, auch wenn ein entfernter Benutzer mithilft.
  - Neue Administratoren werden per Fingerabdruck bestätigt (Einstellungen → Sicherheit → Passwort ändern → Mein Konto zeigt den eigenen).
  - Ordnerberechtigungen mit Gruppen an einem Ort (Team → Berechtigungen): eingeschränkte Ordner mit Pfad, Gruppen mit Mitgliedern, Übersicht „Nach Benutzer“, mehrere Ordner auf einmal, Schloss im Baum. Gruppennamen verschlüsselt.
  - Eigenes Datenbank-Konto pro Benutzer, Rollen Nur lesen / Bearbeiten / Administrator, serverseitig über Row-Level-Security durchgesetzt (Team → Benutzer & Rechte).
  - Änderungen anderer erscheinen sofort; gleichzeitige Änderungen werden erkannt.
  - Entfernen eines Benutzers erneuert den Team-Schlüssel; ältere Programmversionen werden serverseitig ausgesperrt.
  - Ohne Server weiterarbeiten: verschlüsselte lokale Kopie, Änderungen werden nach dem Wiederverbinden übertragen; bei gleichzeitigen Änderungen an einer Sitzung bleibt die eigene Fassung als Konflikt-Kopie erhalten.
  - Anleitungen: [PostgreSQL](SERVER-SETUP.md) · [SQL Server](SQLSERVER-SETUP.md).
- **Lostippen im Baum**:
  - Ordner oder Eintrag markieren und lostippen, z. B. „Inter“, springt zum passenden Eintrag (auch in zugeklappten Ordnern).
  - Erneutes Drücken desselben Buchstabens springt weiter.
  - Esc bricht ab.
- **Passwort-Generator** im Sitzungseditor: Länge, Zeichengruppen, ohne verwechselbare Zeichen, Stärkeanzeige.
- **Einmalcodes (OTP/TOTP)** pro Sitzung:
  - Geheimnis als `otpauth://`-Link oder Base32 eingeben; wird getrennt verschlüsselt gespeichert.
  - „Einmalcode kopieren“ in Befehlsleiste und Kontextmenü.
  - In der Übersicht als eigenes Feld: verborgen wie das Passwort, aufgedeckt mit aktuellem Code und Restzeit.
  - SSH-Rückfragen nach dem Code werden automatisch beantwortet.
- **VNC, TeamViewer, AnyDesk** als Sitzungstypen. Sie starten die installierten Clients, Passwörter nie über die Kommandozeile.
- **Weitere Eintragstypen** (Übersicht: [docs/SITZUNGSTYPEN.md](SITZUNGSTYPEN.md)):
  - Im Terminal-Tab: Telnet (eigener Client, Auto-Login mit Klartext-Warnung), serielle Konsole (Baudrate, Parität, Flusssteuerung pro Sitzung), Container (`docker`/`kubectl exec`), Azure Bastion und AWS SSM, iDRAC/iLO-SOL.
  - Weboberflächen eingebettet im Tab (WebView2, Windows) mit Zugangsdaten-Vorbelegung – pro Sitzung auch im Standardbrowser; dazu VM-Konsolen (Proxmox, ESXi, Hyper-V) und iDRAC/iLO/IPMI.
  - Dateibrowser auch für FTP/FTPS; SSH-Server ohne SFTP über die Shell (SCP-Rückfall).
  - Zugangsdaten ohne Verbindung und Dokumente (Markdown) direkt in der Datei.
  - Extern: PowerShell-Remoting, Mosh, Datenbank-Clients (SSMS, psql, DBeaver …), Windows-Freigaben, RustDesk, Splashtop, Chrome Remote Desktop, X2Go, NoMachine, Citrix, WinBox (MikroTik).
  - Pro Sitzung „vorher VPN verbinden“ (rasdial, WireGuard, OpenVPN).
- **SSH für Fortgeschrittene**:
  - Schlüsselbibliothek in der Datenquelle für alle Benutzer (Werkzeuge → SSH-Schlüssel: importieren, einfügen, Ed25519 erzeugen, öffentlichen Schlüssel kopieren). Auf Team-Servern lässt sich ein Schlüssel einem Ordner zuordnen; dann gelten dessen Berechtigungen.
  - Pro Sitzung zusätzlich eine Schlüsseldatei auf dem Rechner (OpenSSH, PEM, PuTTY-PPK; Ed25519, ECDSA, RSA). Die Passphrase wird beim Verbinden abgefragt und nur bis zum Programmende gemerkt.
  - SSH-Agent: unter Windows OpenSSH-Agent und Pageant (oder eine Named Pipe aus `SSH_AUTH_SOCK`), unter macOS/Linux `SSH_AUTH_SOCK`.
  - Jump-Hosts: einer oder mehrere hintereinander (wie ProxyJump), als Verweis auf eine andere SSH-Sitzung oder direkt als `benutzer@host:port`. Jump-Hosts der gewählten Sitzungen werden mitgenommen.
  - Port-Weiterleitungen: lokal, entfernt und dynamisch (SOCKS). Der Tab zeigt den Zustand jeder Weiterleitung; weitere lassen sich während der Sitzung im OpenSSH-Stil starten (`-L 8080:intern:80`, `-D 1080`).
  - Im externen Terminal (OpenSSH) gelten Jump-Hosts (`-J`), Weiterleitungen (`-L`/`-R`/`-D`) und die Schlüsseldatei (`-i`) ebenso.
  - SSH-Agent weiterreichen (`ssh -A`) pro Sitzung. Solche Sitzungen starten immer im externen Terminal, weil das eingebettete Terminal es nicht kann.
- **SFTP-Dateibrowser** als Tab:
  - Öffnen über „Dateien“ im SSH-Tab oder über das Kontextmenü.
  - Hoch- und Herunterladen (auch per Drag & Drop), ganze Ordner hoch- und herunterladen, Ordner anlegen, umbenennen, löschen, Rechte ändern (chmod, auch über SCP und FTP mit `SITE CHMOD`).
  - Übertragungen laufen nacheinander in einer Warteschlange unten im Tab, mit Fortschritt, Abbrechen und Entfernen.
  - Abgebrochene Übertragungen lassen sich fortsetzen (SFTP, SCP und FTP). Halbfertige Downloads liegen bis dahin als `.itdesk-part` neben dem Ziel.
- **Verschlüsselte Sicherung** (Datenquelle → Sicherung erstellen): der ganze Inhalt der Datenquelle als eigene `.itdesk`-Datei mit
  eigenem Passwort, auch Passwörter, Einmalcodes, SSH-Schlüssel und Anhänge. Die Sicherung lässt sich direkt öffnen oder über
  „Sicherung einspielen …“ in eine leere Datenquelle übertragen, etwa in einen neuen Team-Server.
  - Vor dem Schreiben prüft IT-Desk, dass alles lesbar ist. Fehlt ein Passwort, Schlüssel oder Anhang, entsteht keine halbe Sicherung.
  - In eine Datei wird alles oder nichts eingespielt. Bricht beim Team-Server die Verbindung ab, spielst du dieselbe Sicherung
    am selben Rechner noch einmal ein: IT-Desk hat sich den Vorgang gemerkt und ergänzt nach Rückfrage nur, was fehlt.
    Inzwischen Geändertes bleibt, Gelöschtes kommt nicht zurück. Ohne diesen Vermerk bleibt es beim „nicht leer“.
  - Beim Team-Server stehen Beginn und Ergebnis (geklappt oder fehlgeschlagen) im Protokoll, Bereich „Sicherungen“.
- **Verbindungsprotokoll** (Team-Server): wer wann welche Sitzung geöffnet hat, manipulationsgeschützt in der Hash-Kette des
  Protokolls. Rechtsklick auf eine Sitzung → „Verbindungsprotokoll …“ oder Team → Verbindungen.
- **Bitwarden-Abgleich** (optional, Einstellungen → Passwortmanager): IT-Desk überträgt Zugangsdaten in einen Ordner deines
  Bitwarden-Tresors, standardmäßig nur Web-Sitzungen, mit Einmalcode. So füllt die Bitwarden-Erweiterung Webseiten auch im
  normalen Browser aus.
  - Team-Datenbanken nur, wenn ein Administrator es unter **Team → Richtlinien** erlaubt (Standard: aus). Dort gelten
    weder Ordnerrechte noch Offline-Richtlinie, und beim Entfernen eines Benutzers bleiben die Zugangsdaten in seinem Tresor.
  - Nur persönliche Einträge: Einträge einer Bitwarden-Organisation fasst IT-Desk nicht an.
  - Nur in diese Richtung: IT-Desk bleibt führend. Gelöschte Sitzungen landen im Bitwarden-Papierkorb.
  - Was du in Bitwarden ergänzt (eigene Felder, weitere Adressen, Favorit, anderer Ordner), bleibt beim nächsten Abgleich erhalten.
  - Würde ein Abgleich alle Logins dieser Datenquelle löschen (auch bei wenigen) oder ab 5 mindestens die Hälfte, hält er im
    Hintergrund an. Von Hand gestartet, fragt er nach.
  - Sperren, Schließen, Ausschalten oder Wechseln bricht einen laufenden Abgleich sofort ab. Der nächste Lauf stellt den richtigen
    Stand wieder her. Änderungen während eines Abgleichs zieht IT-Desk danach einmal nach.
  - Über die offizielle Bitwarden-CLI (`bw`). Das Master-Passwort wird nie gespeichert. Nach dem ersten Entsperren gleicht IT-Desk
    Änderungen automatisch ab, bis IT-Desk gesperrt oder beendet wird.
  - Bitwarden.com, die EU-Region, Vaultwarden und eigene Server.
- **Dokument-Anhänge** pro Sitzung (Übersicht → Anhänge): Handbücher, Konfigurationen oder Netzpläne bis 10 MB je Datei.
  - Ende-zu-Ende verschlüsselt in der Datei bzw. auf dem Team-Server; es gelten die Rechte des Ordners.
  - Öffnen mit dem Standardprogramm über eine entschlüsselte Kopie, die beim Beenden gelöscht wird. Ausführbare Dateien werden nur gespeichert, nie direkt gestartet.
- **Einstellungen** (Strg+, oder Zahnrad oben rechts): Darstellung, Terminal, Sicherheit und Updates an einem Ort.
- **Terminal-Einstellungen** (Einstellungen → Terminal): Schriftart, Größe, zwölf Farbschemata (hell und dunkel), Cursorform und Blinken, Verlauf, Glocke (Aufblinken/Ton), Kopieren beim Markieren; mit Live-Vorschau.
  - Pro Sitzung abweichend einstellbar (Sitzung bearbeiten → SSH → Terminal); jede Angabe einzeln oder „wie global“.
- **Syntax-Hervorhebung** (Werkzeuge → Syntax-Hervorhebung):
  - Regelsets „Für alle“ liegen in der Datenquelle, „Persönlich“ nur lokal.
  - Ein Set ist Standard; pro SSH-Sitzung wählbar: Standard, Keine oder ein bestimmtes Set.
  - Auch pro Ordner: Sitzungen mit „Standard“ übernehmen das Set des nächsten Ordners darüber (z. B. ein Switch-Set für den Ordner „Netzwerk“).
  - Vorlagen: Netzwerk allgemein, Cisco IOS/NX-OS, Aruba AOS-CX/AOS-S, Juniper Junos, MikroTik RouterOS, FortiGate, Firewall, Debian/Ubuntu, RHEL/Rocky/Alma, Docker/Kubernetes, Linux-Logs, Windows/PowerShell und „Nur Fehler und Warnungen“.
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
- Optional: Anmeldung mit zweitem Faktor beim Öffnen (Code aus einer Authenticator-App, Wiederherstellungscodes; Einstellungen → Sicherheit)
- Sicherheitsschlüssel (YubiKey und andere FIDO2-Schlüssel) als zweiter Faktor, unter Windows: Einstellungen → Sicherheit →
  „Sicherheitsschlüssel“. Beim Hinzufügen wird der Schlüssel sofort einmal abgefragt, damit du dich nicht aussperrst. Beim
  Start fragt IT-Desk den Schlüssel direkt ab; der Code aus der App bleibt als Ausweg.
- Wake-on-LAN und „Netzwerk prüfen“ (Ping, Port, Traceroute) im Kontextmenü; Eintragstyp „Zertifikat“ mit Ablaufdatum
- Übersichtsseite mit Kennzahlen, Verteilung nach Typ und zuletzt geänderten Einträgen (Datenquelle oder Ordner); Detailansicht mit Kopieren-Buttons; Passwort anzeigen/kopieren (Zwischenablage wird nach 30 s geleert)
- **SSH eingebettet in Tabs**: eigenes xterm-kompatibles Terminal (256 Farben/Truecolor, UTF-8, vim/top/htop, Maus, Scrollback, Markieren & Kopieren), Host-Schlüssel-Prüfung mit Warnung bei Änderung, Anmeldung per Passwort, Rückfrage (z. B. Einmalcode) oder Schlüssel aus `~/.ssh`
- RDP extern über mstsc bzw. FreeRDP mit hinterlegten Zugangsdaten (jetzt optional, siehe oben), Web im Standardbrowser, SSH optional im System-Terminal. Pro Eintrag festlegbar unter Optionen („Extern im Terminalfenster starten statt im Tab“ für SSH, Container, Cloud-Shell und Datenbank-Clients)
- Mehrere Datenquellen (lokale Dateien, PostgreSQL- und SQL-Server) unter Datenquelle → Verwalten und oben in der Navigation umschalten; beim Start öffnet die zuletzt verwendete
- Einrichtungsassistent beim ersten Start und unter Datenquelle → Hinzufügen: Datenquelle wählen (Lokal, PostgreSQL, SQL Server), dann Datei anlegen/öffnen bzw. Datenbank einrichten oder verbinden – mit unterstützten Versionen und Link zur Anleitung
- Passwort auf Wunsch auf dem Gerät merken (Windows: mit dem Windows-Konto verschlüsselt, DPAPI) – dann öffnet die Datenquelle ohne Eingabe; „Sperren“ fragt trotzdem
- Favoriten, helles/dunkles Design
- Eigene Symbole und Farben für Ordner und Sitzungen (Standard nach Typ), Anzeige des Verbindungszustands der Datenquelle (Lokal / Online / Offline)

## Terminal-Tastenkürzel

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
