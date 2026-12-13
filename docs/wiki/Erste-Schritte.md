# Erste Schritte

Diese Anleitung führt dich der Reihe nach durch die Einrichtung, von der Installation bis zur geprüften Sicherung.
Jeder Schritt sagt, was du brauchst und woran du merkst, dass er geklappt hat.

Zuerst eine Entscheidung:

| Du arbeitest … | Daten liegen in … | Weiter mit |
|---|---|---|
| allein | einer verschlüsselten `.itdesk`-Datei auf deinem Rechner | [Teil A](#teil-a-allein-mit-einer-datei) |
| im Team | einer Team-Datenbank (PostgreSQL oder SQL Server) mit lokaler Kopie für unterwegs | [Teil B](#teil-b-im-team-mit-einem-server) |

Du kannst später wechseln: Eine Datei lässt sich als Sicherung in eine neue Team-Datenbank einspielen.

## Teil A: Allein mit einer Datei

### Schritt 1: IT-Desk installieren

Die Links und Befehle hier zeigen auf Version `<version>`. Alle Versionen stehen unter
[GitHub Releases](https://github.com/Zenutrix/IT-Desk/releases), eine Übersicht auf der [Download-Seite](https://it-desk.at/download.html).

::: os
@@ Windows
1. [ITDesk-<version>-win-x64-Setup.exe](https://github.com/Zenutrix/IT-Desk/releases/download/v<version>/ITDesk-<version>-win-x64-Setup.exe) herunterladen und doppelklicken.
2. Meldet Windows „Der Computer wurde durch Windows geschützt“: **Weitere Informationen → Trotzdem ausführen**. Das kommt,
   weil IT-Desk neu ist und noch nicht oft heruntergeladen wurde.
3. Der Installer braucht keine Adminrechte. Updates kommen später von selbst.

Ohne Installation: [ITDesk-<version>-win-x64.zip](https://github.com/Zenutrix/IT-Desk/releases/download/v<version>/ITDesk-<version>-win-x64.zip) entpacken und `ITDesk.exe` starten.

Ohne Rückfragen installieren (PowerShell, etwa für die Softwareverteilung; installiert für den angemeldeten Benutzer):

```powershell
.\ITDesk-<version>-win-x64-Setup.exe --silent
```
@@ Linux
Im Terminal:

```bash
mkdir -p ~/it-desk && cd ~/it-desk
curl -fsSL https://github.com/Zenutrix/IT-Desk/releases/download/v<version>/ITDesk-<version>-linux-x64.tar.gz | tar -xz
./ITDesk
```

Oder [ITDesk-<version>-linux-x64.tar.gz](https://github.com/Zenutrix/IT-Desk/releases/download/v<version>/ITDesk-<version>-linux-x64.tar.gz) im Browser laden und entpacken.
`tar -xz` entpackt direkt beim Herunterladen. Für einen Eintrag im Startmenü die Datei `ITDesk` mit deiner
Desktopumgebung verknüpfen.
@@ macOS
Für Macs mit Apple-Chip (M1 und neuer). Im Terminal (Programme → Dienstprogramme → Terminal):

```bash
mkdir -p ~/it-desk && cd ~/it-desk
curl -fsSL https://github.com/Zenutrix/IT-Desk/releases/download/v<version>/ITDesk-<version>-osx-arm64.tar.gz | tar -xz
xattr -dr com.apple.quarantine .
./ITDesk
```

`xattr` entfernt die Download-Markierung. Das ist nötig, weil IT-Desk noch nicht von Apple beglaubigt ist; sonst
blockiert macOS den Start mit „kann nicht geöffnet werden“.
:::

Geklappt, wenn: IT-Desk startet und der Einrichtungsassistent erscheint.

### Schritt 2: Datei anlegen

Im Assistenten **Lokal → Neue Datei anlegen** wählen, Speicherort angeben und ein **Master-Passwort** festlegen.

- Das Master-Passwort verschlüsselt alles in der Datei. Ohne es kommt niemand an die Inhalte, auch du nicht.
  Leg es in deinem Passwortmanager ab.
- Auf Wunsch merkt sich IT-Desk das Passwort auf diesem Gerät (Windows: mit deinem Windows-Konto verschlüsselt).
  „Sperren“ (Strg+L) fragt trotzdem danach.

Geklappt, wenn: das Hauptfenster mit leerem Baum erscheint.

### Schritt 3: Einträge anlegen oder übernehmen

- **Neu anlegen:** Rechtsklick in den Baum → Ordner bzw. Eintrag. Sitzungstyp wählen, Host und Zugangsdaten eintragen.
- **Aus Remote Desktop Manager übernehmen:** **Datenquelle → Importieren**. IT-Desk zeigt erst eine Vorschau mit allen
  Problemen. Übernommen wird nichts, bevor du „Übernehmen“ klickst. Passwörter kommen über den CSV-Export von RDM dazu,
  siehe [Funktionen](../FUNKTIONEN.md).

Geklappt, wenn: ein Doppelklick auf einen Eintrag die Sitzung öffnet.

### Schritt 4: Absichern und sichern

1. **Einstellungen → Sicherheit:** zweiten Faktor einschalten (Authenticator-App oder YubiKey).
2. **Datenquelle → Sicherung erstellen:** eine Sicherung mit eigenem Passwort auf einem anderen Gerät ablegen, etwa auf
   einem USB-Stick oder dem NAS. Wiederhole das regelmäßig.
3. Festplattenverschlüsselung des Rechners einschalten (BitLocker, FileVault, LUKS).

Fertig. Alles Weitere zur App steht in den [Funktionen](../FUNKTIONEN.md).

## Teil B: Im Team mit einem Server

Du brauchst:

- einen Server oder eine VM im Firmennetz: Ubuntu 24.04/26.04 oder Debian 13 (empfohlen, mit Einrichtungsskript) oder
  Windows Server,
- Administratorrechte auf diesem Server,
- etwa eine Stunde für alle Schritte.

### Schritt 1: Datenbank auf dem Server einrichten

PostgreSQL oder SQL Server? Nimm PostgreSQL, wenn es keinen Grund dagegen gibt. SQL Server lohnt sich, wenn ihr ihn
ohnehin betreibt und sichert.

::: os
@@ Linux
Das Einrichtungsskript fragt alles in Dialogen ab, installiert die Datenbank in Docker und sichert den Server gleich mit
ab (Firewall, Verschlüsselung, SSH, automatische Updates, tägliche Sicherung). Auf dem Server:

```bash
curl -fsSLO https://github.com/Zenutrix/IT-Desk/releases/download/channel-beta/itdesk-server-setup.sh
sudo bash itdesk-server-setup.sh
```

Jeder Schritt mit allen Fragen erklärt: [Linux-Server einrichten](Linux-Server-einrichten.md).

Geklappt, wenn: das Skript am Ende den **Verbindungscode** anzeigt.
@@ Windows
PostgreSQL oder SQL Server Express mit dem Installer einrichten, Verschlüsselung und Firewall einstellen, wie in
[Windows-Server einrichten](Windows-Server-einrichten.md) beschrieben.

Geklappt, wenn: die Datenbank als Dienst läuft und `Test-NetConnection <server> -Port 5432` (bzw. 1433) vom Arbeitsplatz
aus `TcpTestSucceeded : True` meldet.
:::

### Schritt 2: Team-Datenbank in IT-Desk anlegen

1. IT-Desk installieren wie in [Teil A, Schritt 1](#schritt-1-it-desk-installieren).
2. Im Einrichtungsassistenten (oder später **Datenquelle → Hinzufügen**) **Team-Server → Neue Team-Datenbank
   einrichten** wählen.
3. Den **Verbindungscode** vom Skript einfügen. IT-Desk füllt Server, Port und Datenbank aus und erkennt den Server an
   seinem Fingerabdruck. Ohne Code (Windows-Server): Server und Port eintragen; IT-Desk zeigt beim Verbinden den
   Fingerabdruck, du vergleichst ihn einmal mit dem Wert auf dem Server und bestätigst zweimal.
4. Einrichtungskonto (`postgres` bzw. `sa`) und Passwort eingeben. Beim Linux-Skript steht es auf dem Server in
   `/opt/itdesk-db/.env` (`sudo cat /opt/itdesk-db/.env`).
5. Deinen eigenen Benutzer anlegen. Du wirst der erste Administrator.

Das Einrichtungskonto braucht IT-Desk danach nur noch für Datenbank-Updates. Im Alltag meldet sich jeder mit seinem
eigenen Konto an.

Geklappt, wenn: unten in der Statusleiste „Online“ steht und der Reiter **Team** erscheint.

### Schritt 3: Warum kein Zertifikat verteilt werden muss

Die Verbindung zum Server ist mit TLS verschlüsselt. Normalerweise müsstest du dafür ein Zertifikat auf jeden Arbeitsplatz
bringen. IT-Desk merkt sich stattdessen den **Fingerabdruck** des Server-Zertifikats, so wie SSH sich Host-Schlüssel
merkt. Ändert sich das Zertifikat, verbindet IT-Desk nicht und warnt dich. Zusätzlich sind alle Inhalte ohnehin
Ende-zu-Ende verschlüsselt: Auch der Datenbankserver selbst kann sie nicht lesen.

Hat deine Firma eine eigene Zertifizierungsstelle, kannst du sie verwenden, siehe
[Eigene Zertifizierungsstelle](Linux-Server-einrichten.md#eigene-zertifizierungsstelle-für-fortgeschrittene).

### Schritt 4: Zweiten Administrator anlegen und bestätigen

Vergessen alle Administratoren ihr Passwort, sind die Daten verloren. Es gibt bewusst keinen Generalschlüssel.

1. **Team → Benutzer & Rechte → Anlegen:** Login, Name, Rolle **Administrator**. IT-Desk schlägt ein Startpasswort vor und
   zeigt es **einmal** an. **Einladung kopieren** erzeugt einen Text mit Download-Link und Verbindungscode, den du per
   E-Mail oder Chat schicken kannst. Das Startpasswort gibst du getrennt weiter, nicht in derselben Nachricht.
2. Der neue Administrator meldet sich an und legt sein eigenes Passwort fest.
3. Er nennt dir seinen **Fingerabdruck**, am besten am Telefon oder persönlich. Du trägst ihn bei ihm ein und bestätigst
   ihn damit. So kann niemand einen falschen Schlüssel unterschieben.

Geklappt, wenn: bei ihm „Bestätigter Administrator“ steht.

### Schritt 5: Kollegen einladen und Rechte vergeben

- **Team → Benutzer & Rechte → Anlegen** für jeden Kollegen, mit der Rolle **Nur lesen** oder **Bearbeiten**. Die
  Einladung (Knopf **Einladung kopieren**) enthält alles, was der Kollege zum Verbinden braucht, außer dem Startpasswort.
- **Team → Berechtigungen:** Ordner auf Gruppen beschränken, etwa „Kunde A nur für die Techniker“. Ordner ohne Regel sehen alle.
- **Team → Richtlinien:** Höchstalter der Offline-Kopien setzen, etwa 14 Tage. Danach löscht IT-Desk die Kopie auf einem
  Gerät, das sich so lange nicht verbunden hat.

### Schritt 6: Vorhandene Einträge übernehmen

- **Aus einer `.itdesk`-Datei:** In der alten Datei **Datenquelle → Sicherung erstellen**. In der noch leeren
  Team-Datenbank **Datenquelle → Sicherung einspielen**.
- **Aus Remote Desktop Manager:** **Datenquelle → Importieren**, wie in [Teil A, Schritt 3](#schritt-3-einträge-anlegen-oder-übernehmen).

Geklappt, wenn: Kollegen die Einträge nach ihrer Anmeldung sehen, soweit ihre Rechte reichen.

### Schritt 7: Backup-Dienst einrichten

Das Linux-Skript sichert schon täglich auf den Server selbst. Der Backup-Dienst legt Kopien auf andere Geräte (Ordner,
Netzwerkfreigabe, SFTP, FTP) und meldet Fehler dem ganzen Team in IT-Desk.

1. Paket [itdesk-backup-service-<version>-linux-x64.tar.gz](https://github.com/Zenutrix/IT-Desk/releases/download/v<version>/itdesk-backup-service-<version>-linux-x64.tar.gz) bzw.
   [itdesk-backup-service-<version>-win-x64.zip](https://github.com/Zenutrix/IT-Desk/releases/download/v<version>/itdesk-backup-service-<version>-win-x64.zip) auf den Datenbankserver
   kopieren und entpacken. Unter Linux direkt auf dem Server:
   ```bash
   curl -fsSL https://github.com/Zenutrix/IT-Desk/releases/download/v<version>/itdesk-backup-service-<version>-linux-x64.tar.gz | tar -xz
   ```
2. Installieren:
   ```bash
   sudo ./install-linux.sh            # Linux
   ```
   ```powershell
   .\install-windows.ps1              # Windows, PowerShell als Administrator
   ```
3. Anmelden: `sudo itdesk-backup-service --open` (Linux) bzw. `itdesk-backup-service.exe --open` (Windows, als Administrator).
   Unter Windows öffnet sich der Browser gleich angemeldet. Auf einem Linux-Server ohne Desktop vom Arbeitsplatz zuerst den
   Tunnel öffnen (`ssh -L 8765:localhost:8765 benutzer@db01.firma.local`), dann den ausgegebenen Link öffnen.
4. **Sicherung einrichten** klicken. Der Assistent führt durch fünf Schritte. Mit dem Linux-Skript eingerichtet heißen die
   Angaben: PostgreSQL, „Ja, in Docker“, Container `itdesk-postgres`, Server `127.0.0.1`, Port `5432`, Datenbank `itdesk`.
5. Im Schritt **Sicherungskonto** „Konto anlegen lassen“ wählen und einmal das Einrichtungskonto eingeben. Der Dienst legt
   das eigene Konto `itdesk_backup` an, das nur sichern darf. Das Admin-Passwort speichert er nicht.
6. Mindestens einen Ablageort auf einem anderen Gerät wählen, dann **Speichern und jetzt sichern**.

Geklappt, wenn: die Übersicht „Zuletzt erfolgreich“ zeigt und die Datei am Ablageort liegt.
Alles dazu: [Backup-Dienst](Backup-Dienst.md).

### Schritt 8: Zurückspielen einmal üben

Eine Sicherung ist erst etwas wert, wenn du sie zurückspielen kannst. Spiel eine Sicherung einmal in eine Probedatenbank
(`itdesk_probe`) ein, wie in [Sicherung und Notfall](Sicherung-und-Notfall.md#zurückspielen) beschrieben.

### Schritt 9: Checkliste durchgehen

Zum Schluss die [Checkliste Absichern](Absichern.md). Danach läuft dein Team-Server sicher und gesichert.

## Wenn etwas nicht klappt

| Problem | Lösung |
|---|---|
| IT-Desk erreicht den Server nicht | Firewall: Ist das Netz des Arbeitsplatzes erlaubt (VPN nicht vergessen)? Test: `Test-NetConnection db01.firma.local -Port 5432` |
| „Das Zertifikat des Servers hat sich geändert“ | Wurde der Server neu aufgesetzt, neuen Verbindungscode holen (`sudo bash itdesk-server-setup.sh --code`). Sonst nicht verbinden und den Administrator fragen |
| „Kein gültiger Verbindungscode“ | Den Code vollständig kopieren, er beginnt mit `itdesk://verbinden?` |
| Kollege sieht einen Ordner nicht | **Team → Berechtigungen → Nach Benutzer** zeigt, warum |
| Backup-Dienst meldet „Kein Zugriff“ | Rechte des Sicherungskontos: im Assistenten **Verbindung prüfen** |
| Anmeldelink des Backup-Dienstes abgelaufen | `--open` erneut ausführen. Ein Link gilt fünf Minuten und nur einmal |
