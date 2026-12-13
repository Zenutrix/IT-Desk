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

Lade die passende Datei unter [Releases](https://github.com/Zenutrix/IT-Desk/releases) herunter.

- **Windows:** `ITDesk-<version>-win-x64-Setup.exe` ausführen. Es braucht keine Adminrechte, Updates kommen von selbst.
- **Windows ohne Installation:** `ITDesk-<version>-win-x64.zip` entpacken und `ITDesk.exe` starten.
- **Linux:** `ITDesk-<version>-linux-x64.tar.gz` entpacken und `ITDesk` starten.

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

- einen Server im Firmennetz: Debian 12/13 oder Ubuntu 22.04/24.04 (empfohlen, mit Einrichtungsskript) oder Windows Server,
- Administratorrechte auf diesem Server,
- etwa eine Stunde für alle Schritte.

### Schritt 1: Datenbank auf dem Server einrichten

**Linux (empfohlen):** Das Einrichtungsskript installiert die Datenbank in Docker und sichert den Server gleich mit ab
(Firewall, TLS, SSH, automatische Updates).

```bash
sudo ./itdesk-server-setup.sh --db postgres --allow 10.0.0.0/24 --hostname db01.firma.local
```

Statt `10.0.0.0/24` das Netz eintragen, aus dem die Kollegen zugreifen. Alles dazu: [Linux-Server einrichten](Linux-Server-einrichten.md).

**Windows:** PostgreSQL oder SQL Server Express installieren und TLS sowie Firewall einstellen, wie in
[Windows-Server einrichten](Windows-Server-einrichten.md) beschrieben.

PostgreSQL oder SQL Server? Nimm PostgreSQL, wenn es keinen Grund dagegen gibt. SQL Server lohnt sich, wenn ihr ihn ohnehin
betreibt und sichert.

Geklappt, wenn: das Skript am Ende Server, Port und Einrichtungskonto anzeigt bzw. die Datenbank unter Windows als Dienst läuft.

### Schritt 2: TLS-Zertifikat auf die Arbeitsplätze bringen

Das Skript erzeugt ein eigenes Zertifikat. Damit IT-Desk es vollständig prüfen kann, verteilst du
`/opt/itdesk-db/tls/server.crt` als vertrauenswürdige Stammzertifizierungsstelle, unter Windows per GPO oder mit:

```powershell
certutil -addstore Root server.crt
```

Hat deine Firma eine eigene Zertifizierungsstelle, nimm deren Zertifikat, siehe
[TLS-Zertifikat auf den Clients](Linux-Server-einrichten.md#tls-zertifikat-auf-den-clients).

### Schritt 3: Team-Datenbank in IT-Desk anlegen

1. IT-Desk installieren wie in [Teil A, Schritt 1](#schritt-1-it-desk-installieren).
2. Im Einrichtungsassistenten (oder später **Datenquelle → Hinzufügen**) **PostgreSQL** bzw. **SQL Server → Neue
   Team-Datenbank einrichten** wählen.
3. Server, Port und Einrichtungskonto eintragen. Das Passwort dazu steht auf dem Linux-Server in `/opt/itdesk-db/.env`
   (`sudo cat /opt/itdesk-db/.env`).
4. Deinen eigenen Benutzer anlegen. Du wirst der erste Administrator.

Das Einrichtungskonto (`postgres` bzw. `sa`) braucht IT-Desk danach nur noch für Datenbank-Updates. Im Alltag meldet sich
jeder mit seinem eigenen Konto an.

Geklappt, wenn: unten in der Statusleiste „Online“ steht und der Reiter **Team** erscheint.

### Schritt 4: Zweiten Administrator anlegen und bestätigen

Vergessen alle Administratoren ihr Passwort, sind die Daten verloren. Es gibt bewusst keinen Generalschlüssel.

1. **Team → Benutzer & Rechte → Anlegen:** Login, Name, Rolle **Administrator**. IT-Desk schlägt ein Startpasswort vor und
   zeigt es **einmal** an. Gib es auf sicherem Weg weiter, nicht per E-Mail.
2. Der neue Administrator meldet sich an und legt sein eigenes Passwort fest.
3. Er nennt dir seinen **Fingerabdruck**, am besten am Telefon oder persönlich. Du trägst ihn bei ihm ein und bestätigst
   ihn damit. So kann niemand einen falschen Schlüssel unterschieben.

Geklappt, wenn: bei ihm „Bestätigter Administrator“ steht.

### Schritt 5: Kollegen einladen und Rechte vergeben

- **Team → Benutzer & Rechte → Anlegen** für jeden Kollegen, mit der Rolle **Nur lesen** oder **Bearbeiten**.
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

1. Paket `itdesk-backup-service-<version>-linux-x64.tar.gz` bzw. `-win-x64.zip` aus dem Release auf den Datenbankserver
   kopieren und entpacken.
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
| IT-Desk erreicht den Server nicht | Firewall: Ist dein Netz bei `--allow` eingetragen? Test: `Test-NetConnection db01.firma.local -Port 5432` |
| Zertifikatsfehler beim Verbinden | Zertifikat aus Schritt 2 fehlt auf diesem Rechner, oder der Servername passt nicht zu `--hostname` |
| Kollege sieht einen Ordner nicht | **Team → Berechtigungen → Nach Benutzer** zeigt, warum |
| Backup-Dienst meldet „Kein Zugriff“ | Rechte des Sicherungskontos: im Assistenten **Verbindung prüfen** |
| Anmeldelink des Backup-Dienstes abgelaufen | `--open` erneut ausführen. Ein Link gilt fünf Minuten und nur einmal |
