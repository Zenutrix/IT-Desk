# Backup-Dienst

Der Backup-Dienst sichert die Team-Datenbank nach Zeitplan und meldet jedes Ergebnis in die Datenbank.
Schlägt eine Sicherung fehl oder bleibt sie länger als 6 Stunden über den geplanten Termin aus, zeigt IT-Desk das
**allen** im Team beim nächsten Abgleich an. Administratoren bekommen den Hinweis, auf dem Server nachzusehen.

- Läuft unter Linux (systemd) und Windows (Windows-Dienst), ein Programm ohne weitere Laufzeit.
- PostgreSQL (`pg_dump`, eigenes Format) und SQL Server (`BACKUP DATABASE … COPY_ONLY`), auch in Docker.
- Ziele: Ordner (auch eine eingebundene Netzwerkfreigabe), SFTP, FTP (mit oder ohne TLS). Mehrere Ziele je Auftrag.
- Aufbewahrung je Ziel: die neuesten *n* Sicherungen bleiben, ältere löscht der Dienst. Er löscht nur Dateien mit der ID des
  Auftrags im Namen, auch nach dem Umbenennen. Ein neuer Auftrag mit dem Namen eines alten fasst dessen Dateien nicht an.
- Die Sicherung ist verschlüsselt wie die Datenbank. Ohne IT-Desk-Konto ist sie unlesbar.

## Installieren

Das Paket [itdesk-backup-service-<version>-linux-x64.tar.gz](https://github.com/Zenutrix/IT-Desk/releases/download/v<version>/itdesk-backup-service-<version>-linux-x64.tar.gz) bzw.
[itdesk-backup-service-<version>-win-x64.zip](https://github.com/Zenutrix/IT-Desk/releases/download/v<version>/itdesk-backup-service-<version>-win-x64.zip) auf den Datenbankserver
kopieren und entpacken. Darin liegen Programm und Installationsskript. Unter Linux direkt auf dem Server:

```bash
mkdir -p ~/itdesk-backup && cd ~/itdesk-backup
curl -fsSL https://github.com/Zenutrix/IT-Desk/releases/download/v<version>/itdesk-backup-service-<version>-linux-x64.tar.gz | tar -xz
```

**Linux** (auf dem Datenbankserver):

```bash
sudo ./install-linux.sh
```

Das Skript kopiert das Programm nach `/usr/local/bin`, legt `/etc/itdesk-backup` (nur root) an und startet den
Dienst `itdesk-backup`. Protokoll: `journalctl -u itdesk-backup`.

**Windows** (PowerShell als Administrator):

```powershell
.\install-windows.ps1
```

Das Skript installiert nach `C:\Program Files\IT-Desk Backup`, richtet den Dienst „IT-Desk Backup“ ein
(automatischer Start, Neustart nach Absturz) und öffnet die Oberfläche gleich angemeldet. Einstellungen liegen in
`%ProgramData%\IT-Desk Backup`; nur SYSTEM und Administratoren dürfen sie lesen.

Die Skripte liegen im Repository unter `tools/backup-service`.

## Oberfläche öffnen

Die Weboberfläche lauscht **nur auf dem Server selbst** (`http://localhost:8765`). Von außen ist sie nicht erreichbar.

- Windows: auf dem Server im Browser öffnen.
- Linux-Server ohne Desktop: vom Arbeitsplatz einen SSH-Tunnel aufbauen und dann lokal öffnen.

```bash
ssh -L 8765:localhost:8765 benutzer@datenbankserver
```

Danach im Browser `http://localhost:8765`.

**Anmelden** mit einem Link, den dir der Dienst auf dem Server erzeugt:

```bash
sudo itdesk-backup-service --open                                  # Linux
& "C:\Program Files\IT-Desk Backup\itdesk-backup-service.exe" --open   # Windows, als Administrator
```

Unter Windows öffnet sich der Browser gleich angemeldet. Auf einem Linux-Server ohne Desktop gibt der Befehl den
Link aus: Tunnel öffnen, dann den Link am Arbeitsplatz im Browser öffnen. Der Link gilt fünf Minuten und nur einmal.
Danach bleibst du in diesem Browser zwölf Stunden angemeldet, auch in neuen Tabs. „Abmelden“ oben rechts beendet
das vorher.

Notweg: Auf der Anmeldeseite unter „Mit dem Zugangsschlüssel anmelden“ den Schlüssel eingeben, den `--token`
statt `--open` anzeigt.

## Sicherung einrichten

„Sicherung einrichten“ startet einen Assistenten mit fünf Schritten. Jeder Schritt erklärt, was er braucht, und
prüft deine Angaben, bevor es weitergeht.

1. **Datenbank:** PostgreSQL oder SQL Server, in Docker oder direkt installiert, dazu Server, Port und Datenbank.
   Beim Linux-Einrichtungsskript heißen die Container `itdesk-postgres` bzw. `itdesk-mssql`. Dann braucht der Server
   keine eigenen Client-Programme. SQL Server ohne Docker braucht einen Sicherungsordner auf diesem Rechner, in den
   der SQL Server schreiben darf.
2. **Sicherungskonto:** Der Dienst sichert nie mit `postgres` oder `sa`, sondern mit einem eigenen Konto. Der
   Assistent legt es für dich an. Du gibst einmal das Admin-Konto ein, das nur für diesen Schritt benutzt und nicht
   gespeichert wird. Das neue Konto (Standardname `itdesk_backup`) bekommt ein zufälliges Kennwort, das du dir nicht
   merken musst. Danach prüft der Assistent Anmeldung, Rechte und die nötigen Programme (`pg_dump` bzw. Docker).
   Wer das Konto lieber selbst anlegt, findet die Befehle im Assistenten unter „So legst du das Konto selbst an“.
3. **Ablageorte:** am besten mindestens einer auf einem anderen Gerät.
   - *Ordner:* lokaler Pfad. Für eine Windows-Freigabe unter Windows den UNC-Pfad (`\\nas\sicherung\itdesk`),
     unter Linux die Freigabe vorher einbinden (z. B. per `/etc/fstab` mit `cifs`) und den Pfad eintragen.
   - *SFTP:* Host, Port, Benutzer, Kennwort, Zielordner. Den Host-Schlüssel merkt sich der Dienst beim ersten Lauf.
     Ändert er sich, bricht die Sicherung ab und meldet das. Nur wenn der Server bewusst neu aufgesetzt wurde:
     Sicherung bearbeiten und „Fingerabdruck neu lernen“ anhaken.
   - *FTP:* am besten mit TLS (explizit oder implizit); das Zertifikat wird wie bei SFTP gemerkt. Unverschlüsseltes FTP
     schickt das FTP-Kennwort im Klartext, nur im abgeschotteten Netz verwenden.
4. **Zeitplan:** jede Nacht, zweimal täglich oder eigene Uhrzeiten (Zeitzone des Servers), dazu, wie viele
   Sicherungen je Ablageort bleiben. Der Assistent rechnet aus, wie viele Tage das zurückreicht.
5. **Abschluss:** Name, Meldung an IT-Desk und eine Zusammenfassung. „Speichern und jetzt sichern“ startet gleich die
   erste Sicherung. Probier jede neue Sicherung einmal so aus.

### Was das Sicherungskonto darf

| Datenbank | Rechte |
|---|---|
| PostgreSQL (ab 14) | Anmelden, alle Daten lesen (`pg_read_all_data`, `BYPASSRLS` für die Zeilensicherheit), Ergebnis in `itdesk.backup_status` eintragen |
| SQL Server | Datenbank sichern (`db_backupoperator`, ohne Lesezugriff auf die Daten), Ergebnis in `itdesk.backup_status` eintragen |

Ändern oder löschen kann das Konto nichts. Die Inhalte in IT-Desk sind ohnehin Ende-zu-Ende verschlüsselt.
Legst du das Konto ein zweites Mal an, bekommt es ein neues Kennwort und die Rechte werden neu gesetzt.

Ältere Aufträge mit `postgres` oder `sa` laufen weiter, die Übersicht weist aber darauf hin. Mit „Jetzt umstellen“
öffnet sich der Assistent direkt beim Sicherungskonto.

Kennwörter zeigt die Oberfläche nie wieder an. Lässt du das Feld beim Bearbeiten leer, bleibt das gespeicherte
Kennwort, solange Server und Benutzer gleich bleiben.

## Unter Windows auf eine Netzwerkfreigabe sichern

Der Dienst läuft als „Lokales System“ und meldet sich im Netz als Computerkonto (`DOMÄNE\SERVER$`) an. Gib diesem
Konto Schreibrechte auf die Freigabe oder lass den Dienst unter einem eigenen Dienstkonto laufen:

```powershell
sc.exe config ITDeskBackup obj= "DOMÄNE\svc-itdesk-backup" password= "<Kennwort>"
```

Das Dienstkonto braucht dann auch Lese- und Schreibrechte auf `%ProgramData%\IT-Desk Backup`.

## Zurückspielen

Die Dateien heißen `itdesk-<auftrag>-<id>-JJJJMMTT-HHMMSS.dump` (PostgreSQL) bzw. `.bak` (SQL Server). Sicherungen einer
früheren Version des Dienstes heißen `itdesk-<auftrag>-JJJJMMTT-HHMMSS…`. Die räumt weiterhin der Auftrag auf, der sie angelegt hat.
Benennst du einen solchen Auftrag um, bleibt das so. Zurückspielen wie
unter [Sicherung und Notfall](Sicherung-und-Notfall.md#zurückspielen) beschrieben.

## Sicherheit

- Weboberfläche nur über `localhost`, Zugriff nur mit Anmeldelink oder Zugangsschlüssel. Fremde Hostnamen werden
  abgewiesen (Schutz gegen DNS-Rebinding).
- Anmeldelink und Sitzungs-Cookie sind mit dem Zugangsschlüssel signiert. Der Link gilt fünf Minuten und nur einmal
  und steht hinter `#` in der Adresse, deshalb taucht er in keinem Server-Protokoll auf. Das Cookie ist für Skripte
  unsichtbar (`HttpOnly`). Anfragen damit nimmt der Dienst nur von der eigenen Seite an, nicht von anderen Seiten
  auf diesem Rechner.
- Einstellungen mit allen Kennwörtern nur für root bzw. SYSTEM und Administratoren lesbar. Unter Windows startet der
  Dienst nicht, wenn im Einstellungsordner Dateien liegen, die nicht von Administratoren stammen.
- Sicherungsdateien sind unter Linux nur für root lesbar (0600, neue Ordner 0700). Sie enthalten die verschlüsselten
  Schlüssel aller Benutzer und gehören nicht in fremde Hände, auch wenn sie ohne Passwort unlesbar sind.
- Datenbank-Kennwörter gehen über Umgebungsvariablen an `pg_dump`, nie über die Kommandozeile. Das gespeicherte
  Kennwort gilt nur, solange Datenbankart, Server, Port, Konto und Container gleich bleiben.
- „Zertifikat nicht prüfen“ gilt nur für eine Datenbank auf demselben Rechner. Zu einem anderen Server prüft der Dienst
  das Zertifikat immer, bei PostgreSQL meldet er sich dort nur per SCRAM an.
- Ein vorhandenes Konto baut der Assistent nur um, wenn es ein Sicherungskonto ist. Teammitglieder und fremde Konten
  lehnt er ab.
- In die Datenbank schreibt der Dienst nur Zeitpunkt, die zufällige Auftrags-ID, Erfolg, die Fehlerart (Datenbank oder
  Ablageort) und den nächsten Termin. Auftragsnamen, Server, Pfade und Fehlertexte bleiben im Verlauf auf dem Server.
  Inhalte bleiben Ende-zu-Ende verschlüsselt.
