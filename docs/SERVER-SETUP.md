# Team-Server einrichten (PostgreSQL)

IT-Desk kann seine Daten statt in einer `.itdesk`-Datei auf einem **PostgreSQL-Server** ablegen, den sich ein Team teilt.
Diese Anleitung führt von einem leeren Server bis zur ersten Anmeldung.
Für Microsoft SQL Server gibt es eine eigene Anleitung: [SQLSERVER-SETUP.md](SQLSERVER-SETUP.md).

**Kurzfassung:**

1. PostgreSQL ab Version 14 installieren (Linux, Windows oder Docker).
2. Netzwerkzugriff und TLS einrichten.
3. In IT-Desk beim ersten Start **PostgreSQL → Neue Team-Datenbank einrichten** wählen (später: **Datenquelle → Hinzufügen → Neue Team-Datenbank einrichten** oder **Team → Einrichten / aktualisieren**). Der Assistent legt Datenbank, Schema, Rollen und den ersten Administrator an.
4. Als Administrator weitere Benutzer anlegen: **Team → Benutzer & Rechte**.

---

## Inhalt

1. [Wie IT-Desk den Server nutzt](#1-wie-it-desk-den-server-nutzt)
2. [PostgreSQL installieren](#2-postgresql-installieren)
3. [Netzwerk, Anmeldung (pg_hba.conf) und Firewall](#3-netzwerk-anmeldung-pg_hbaconf-und-firewall)
4. [TLS (Verschlüsselung der Verbindung)](#4-tls-verschlüsselung-der-verbindung)
5. [Einrichten mit dem Assistenten](#5-einrichten-mit-dem-assistenten)
6. [Alternative: SQL-Skript für den DBA](#6-alternative-sql-skript-für-den-dba)
7. [Benutzer, Rollen und Passwörter](#7-benutzer-rollen-und-passwörter)
8. [Sicherung und Wiederherstellung](#8-sicherung-und-wiederherstellung)
9. [Updates und Versionssperre](#9-updates-und-versionssperre)
10. [Testserver mit Docker (Entwicklung)](#10-testserver-mit-docker-entwicklung)
11. [Fehlerbehebung](#11-fehlerbehebung)

---

## 1. Wie IT-Desk den Server nutzt

### Ende-zu-Ende-Verschlüsselung

- Alle Inhalte (Namen, Hosts, Benutzer, Passwörter, Notizen, SSH-Schlüssel) werden **im Client verschlüsselt**.
- Der Server und ein DBA sehen nur IDs, Ordnerstruktur, Versionsnummern und Zeitstempel.
- Ein Datenbank-Backup ist ohne die Passwörter der Benutzer wertlos.
- Sicherungen nach Zeitplan macht der [Backup-Dienst](wiki/Backup-Dienst.md). Er trägt jedes Ergebnis in die Tabelle
  `backup_status` ein (Zeitpunkt, Auftrag, Erfolg, Meldung, nächster Termin; keine Inhalte). IT-Desk liest sie beim Abgleich
  und zeigt Fehler und ausgebliebene Sicherungen allen Benutzern an.

### Benutzer und Schlüssel

- Jeder Benutzer hat ein **eigenes Datenbank-Konto** (Login).
- Sein IT-Desk-Passwort schützt seine persönlichen Schlüssel (X25519 und ML-KEM-768, Argon2id). Die Datenbank bekommt dieses Passwort nie zu sehen:
  Für das Login leitet IT-Desk daraus ein eigenes Passwort ab (Argon2id, Präfix `Itd1-`, Salt aus dem Login).
  Wer die Datenbank betreibt oder Anmeldungen mitschneidet, kann damit nichts entschlüsseln.
  - Das abgeleitete Login hängt bewusst nicht am Server- oder Datenbanknamen. So bleibt es gültig, wenn die Datenbank umbenannt,
    unter anderem Namen wiederhergestellt oder über einen anderen Alias erreicht wird. Wer dasselbe Passwort für denselben
    Login auf zwei IT-Desk-Servern nutzt, hat dort auch dasselbe Datenbank-Login.
  - Folge: Mit dem IT-Desk-Passwort kann man sich nicht direkt mit psql, pgAdmin o. ä. anmelden.
  - Konten aus älteren Versionen müssen einmal umgestellt werden. Dabei geht das Passwort einmal an den Datenbankserver, deshalb
    fragt IT-Desk vorher nach („Konto einmalig umstellen und anmelden“). Hat sich ein Konto auf einem Rechner schon mit dem
    abgeleiteten Login angemeldet, sendet IT-Desk dort das Passwort nie wieder – auch nicht, wenn der Server die Anmeldung ablehnt.
    Das gilt pro Datenquelle, so wie sie eingetragen ist: Wird derselbe Server unter anderem Namen, per IP-Adresse oder mit anders
    geschriebenem Datenbanknamen eingetragen, fragt IT-Desk dort erneut nach.
- Der gemeinsame **Team-Schlüssel** liegt pro Benutzer verpackt in der Datenbank, quantensicher hybrid (X25519 + ML-KEM-768,
  siehe [Quantensichere Verfahren](#quantensichere-verfahren)).
- Wird ein Benutzer entfernt, erzeugt IT-Desk einen neuen Team-Schlüssel und verschlüsselt alles neu. Liefert der Server den
  entfernten Benutzer danach trotzdem noch aus, bricht der Wechsel ab, statt ihm den neuen Schlüssel zu geben.
  - Das gilt auch, wenn der entfernte Benutzer mit dem Betreiber der Datenbank zusammenarbeitet: Bestätigungen und Kettenglieder
    unterschreiben Administratoren mit ihrem persönlichen Schlüssel, der alte Team-Schlüssel nützt dafür nichts (siehe unten).
  - Bis zu seiner Entfernung gespeicherte Daten kennt er ohnehin. Ändere deshalb Zugänge, die er gesehen hat.

### Schutz vor untergeschobenen Schlüsseln

Wer die Datenbank betreibt, könnte versuchen, einen eigenen Team-Schlüssel unterzuschieben oder einen öffentlichen Schlüssel
auszutauschen, um so an neue Daten zu kommen. IT-Desk verhindert das:

- **Persönlicher Signaturschlüssel:** Jeder Benutzer erzeugt bei seiner ersten Anmeldung auf seinem eigenen Rechner einen
  hybriden Schlüssel (Ed25519 + ML-DSA-65; eine Signatur gilt nur, wenn beide Teile stimmen). Er ist mit seinem Passwort geschützt; niemand sonst kennt ihn, auch nicht, wer das Konto angelegt hat.
  Seinen **Fingerabdruck** (z. B. `7K3M-QX2D-9PRT-4HWA`) sieht jeder unter **Einstellungen → Sicherheit → Passwort ändern … → Mein Konto**.
- **Administrator-Log** (Tabelle `admin_log`): legt fest, wer bestätigter Administrator ist. Jede Änderung unterschreibt ein
  bisheriger Administrator; den ersten Eintrag der einrichtende Administrator. IT-Desk merkt sich auf jedem Rechner den zuletzt
  geprüften Stand und akzeptiert nur Logs, die ihn unverändert enthalten.
- **Schlüsselkette** (Tabelle `key_chain`): Jeden Team-Schlüssel unterschreibt ein bestätigter Administrator. IT-Desk merkt sich
  das zuletzt geprüfte Glied und akzeptiert einen anderen Team-Schlüssel nur über eine lückenlose Kette. Sonst verbindet es sich
  nicht und meldet „Der Team-Schlüssel auf dem Server hat sich geändert …“.
- **Bestätigte öffentliche Schlüssel** (Spalten `users.key_proof`, `key_proof_by`): Beim Schlüsselwechsel verpackt IT-Desk den
  neuen Team-Schlüssel nur für öffentliche Schlüssel, die ein bestätigter Administrator unterschrieben hat. Ein ausgetauschter
  oder eingeschleuster Schlüssel fällt auf, der Wechsel bricht mit dem Namen des Benutzers ab. Abhilfe: dessen Passwort
  zurücksetzen, dann erneut wechseln.
- **Administrator befördern:** Die Rolle allein reicht nicht. Der neue Administrator meldet sich einmal an und nennt seinen
  Fingerabdruck; ein bestätigter Administrator trägt ihn unter **Benutzer & Rechte** in dessen Zeile ein und klickt
  **Als Administrator bestätigen**. Passt der Fingerabdruck nicht, hat jemand den Schlüssel in der Datenbank verändert.
  Bis zur Bestätigung kann der neue Administrator keine Benutzer anlegen, zurücksetzen, befördern oder entfernen und keinen
  Schlüssel wechseln.
- **Herabstufen, Entfernen oder Passwort zurücksetzen eines Administrators** nimmt ihn aus dem Log. Seine Bestätigungen
  unterschreibt der ausführende Administrator dabei neu. Nach einem Zurücksetzen wird er wie beim Befördern neu bestätigt.
- **Datenbanken aus 0.1.0-beta.1** bekommen Log und Kette bei der ersten Anmeldung eines Administrators mit der neuen Version.
  Er wird erster Eintrag. IT-Desk zeigt ihm dabei die Liste aller anderen Benutzer; erst wenn er sie bestätigt, werden deren
  öffentliche Schlüssel einmalig bestätigt. Steht dort ein Name, den er nicht kennt, bestätigt er nicht. Alle anderen
  Administratoren bestätigt ihr danach per Fingerabdruck.
- **Grenzen:**
  - Beim ersten Verbinden übernimmt ein Rechner Log und Kette so, wie der Server sie zeigt. Wer die Datenbank schon vorher
    manipuliert, fällt dabei nicht auf.
  - Ein entfernter oder herabgestufter **Administrator** könnte zusammen mit dem Betreiber Rechner täuschen, die seit seiner
    Entfernung nicht mehr verbunden waren. Rechner, die die Entfernung einmal gesehen haben, lehnen das ab. Ohne einen
    unabhängigen, ständig erreichbaren Dienst lässt sich das nicht weiter schließen.
  - Seine eigene Rolle kann ein Administrator nicht herabsetzen; das macht ein anderer bestätigter Administrator.
  - Gibt es nur **einen bestätigten Administrator** und fällt er aus (Passwort vergessen, ausgeschieden), kann niemand mehr
    Benutzer anlegen, befördern oder den Schlüssel wechseln. Dann bleibt nur, die Datenbank neu einzurichten. Bestätigt deshalb
    möglichst zwei Administratoren.
  - Wer Schreibrechte als Datenbank-Administrator hat, kann das Log mit unsinnigen Einträgen unbrauchbar machen. Das fällt sofort
    auf (IT-Desk verbindet sich nicht mehr), verschafft aber keinen Zugang zu Daten.
- **Datenbank absichtlich neu eingerichtet?** Dann erscheint die Meldung zu Recht. Im Anmeldefenster lässt sich dem neuen Schlüssel
  ausdrücklich vertrauen („Datenbank wurde neu eingerichtet – neuem Schlüssel vertrauen“). Nur tun, wenn sicher ist, dass die
  Datenbank wirklich neu eingerichtet wurde. Wer den Einrichtungsassistenten selbst ausführt, muss nichts tun.

### Quantensichere Verfahren

Schutz gegen „jetzt mitschneiden oder sichern, später mit einem Quantenrechner entschlüsseln“. Details:
[TECHSTACK.md, Abschnitt Sicherheit](TECHSTACK.md#4-sicherheit).

- Neue Datenquellen, neue Benutzer und zurückgesetzte Passwörter sind von Anfang an hybrid (X25519 + ML-KEM-768 für den
  Team-Schlüssel, Ed25519 + ML-DSA-65 für Signaturen).
- **Bestehende Datenquellen** stellen sich selbst um, sobald die Datenbank auf Schema-Stand 6 aktualisiert ist
  (**Team → Einrichten / aktualisieren**):
  1. Jeder Benutzer bekommt seine neuen Schlüssel bei der nächsten Anmeldung mit Passwort.
  2. Meldet sich danach ein bestätigter Administrator an, verpackt IT-Desk den Team-Schlüssel für diese Benutzer hybrid neu.
     Unter **Benutzer & Rechte** zeigt IT-Desk, für wen das schon geschehen ist.
  3. Haben alle Benutzer neue Schlüssel, wechselt IT-Desk bei der nächsten Anmeldung eines Administrators einmal den
     Team-Schlüssel und verschlüsselt alles neu. Ab dann ist er nur noch hybrid verpackt, und ein Zurückfallen auf
     klassische Verfahren wird abgelehnt.
- Bitte deshalb alle Benutzer bald einmal anmelden lassen. Konten, die niemand mehr nutzt, entfernen: Sie halten den
  Umstieg auf.
- Der Fingerabdruck eines Administrators ändert sich mit dem Umstieg einmal. Wer ihn notiert hat, schaut unter **Mein Konto**
  nach dem neuen.

### Rechte

Es gibt drei Rollen:

| Rolle | Darf |
|-------|------|
| Nur lesen | Sitzungen sehen und verbinden |
| Bearbeiten | zusätzlich Sitzungen, Ordner und Bibliothek ändern |
| Administrator | zusätzlich Benutzer und Rechte verwalten |

Die Rechte werden **auf dem Server** durchgesetzt (PostgreSQL-Rollen und Row-Level-Security). Sie gelten auch bei direktem Datenbankzugriff.

Zusätzlich lassen sich einzelne Ordner auf bestimmte Benutzer beschränken ([Ordnerberechtigungen](#ordnerberechtigungen)).

### Gleichzeitiges Arbeiten

- Änderungen anderer Benutzer erscheinen sofort (LISTEN/NOTIFY).
- Ändern zwei Benutzer gleichzeitig denselben Eintrag, gewinnt der erste. Der zweite bekommt einen Hinweis, und die Ansicht wird neu geladen.

### Offline arbeiten (lokale Kopie)

- Jeder Client hält eine **lokale Kopie** der Datenquelle, verschlüsselt wie auf dem Server. Sie liegt unter `%LOCALAPPDATA%\IT-Desk\cache` (Windows) , `~/.local/share/IT-Desk/cache` (Linux) bzw. `~/Library/Application Support/IT-Desk/cache` (macOS), eine Datei pro Server, Datenbank und Benutzer.
- Ist der Server nicht erreichbar, öffnet IT-Desk die lokale Kopie mit demselben Passwort. Die Statusleiste zeigt „Offline“ und die Zahl der ausstehenden Änderungen.
- **Bewusst offline arbeiten:** **Datenquelle → Offline arbeiten** trennt die Verbindung, auch wenn der Server erreichbar ist (z. B. im Zug oder bei teurer Verbindung). IT-Desk arbeitet dann nur mit der lokalen Kopie, sammelt Änderungen und versucht nicht ständig neu zu verbinden. **Wieder verbinden** überträgt alles Gesammelte.
- Offline gemachte Änderungen werden nach dem Wiederverbinden automatisch übertragen (sofort von Hand: **Team → Jetzt abgleichen**).
- Hat inzwischen jemand anderes **dieselbe Sitzung** geändert, bleibt dessen Fassung erhalten; die eigene landet als Kopie „… (Konflikt Name, Datum)“ daneben. Bei Ordnern und der Bibliothek gilt der Server-Stand, mit Hinweis in der Statusleiste.
- Haben zwei Leute offline **dieselbe Sitzung gelöscht und geändert**, geht die Änderung nicht verloren: Sie wird als neue Sitzung wiederhergestellt. Eine Änderung überschreibt nie still die Arbeit eines anderen.
- Wer seinen Zugang verliert, dessen lokale Kopie wird bei der nächsten Verbindung gelöscht. Solange der Server nicht erreichbar ist, kann er sie aber noch öffnen. Das sind dieselben Daten, die er vorher schon sehen durfte. Nach einem Schlüsselwechsel sind neue Daten für ihn trotzdem unlesbar.
- **Höchstalter der Offline-Kopie:** Unter **Team → Richtlinien** legt ein Administrator fest, wie lange eine Kopie ohne Verbindung geöffnet werden darf (1 Tag bis 90 Tage oder unbegrenzt). Jeder Client merkt sich den Wert beim Abgleich, zusammen mit dem Zeitpunkt der letzten Verbindung, versiegelt mit dem Team-Schlüssel. Ist die Frist abgelaufen oder die Uhr zurückgestellt, löscht IT-Desk die Kopie beim Öffnen. Enthält sie noch nicht übertragene Änderungen, bleibt sie stattdessen gesperrt liegen: Ohne Verbindung öffnet sie nicht mehr, beim nächsten Verbinden werden die Änderungen übertragen. Mit Verbindung geht es normal weiter. Ehrlich gesagt: Das schützt vor dem üblichen Fall (Laptop eines ausgeschiedenen Mitarbeiters), nicht vor jemandem, der die Kopie vorher gezielt ausliest. Wer ausscheidet, sollte deshalb immer auch entfernt werden.
- Benutzerverwaltung, Passwort ändern und Schlüsselwechsel gehen nur online.

### Was auf dem Server angelegt wird

| Objekt | Zweck |
|--------|-------|
| Schema `itdesk` | Tabellen `folders`, `entries`, `objects`, `users`, `vault`, `key_chain`, `audit`, `schema_info`, `migrations`, `acl_folders`, `acl_members`, `acl_groups`, `acl_state`, `groups`, `group_members` |
| Gruppenrollen | `itd_<datenbank>_readonly`, `itd_<datenbank>_user`, `itd_<datenbank>_admin` (ohne Login) |
| Funktionen | `itdesk.admin_*` zur Benutzerverwaltung. Admins brauchen dadurch kein `CREATEROLE`. |
| Login-Rollen | eine pro IT-Desk-Benutzer, z. B. `anna.muster` |

> Rollen gelten in PostgreSQL **serverweit**. Ein Login-Name kann deshalb nur in **einer** IT-Desk-Datenbank pro Server verwendet werden.

---

## 2. PostgreSQL installieren

Unterstützt wird **PostgreSQL 14 oder neuer**:

| Version | Unterstützt |
|---------|-------------|
| PostgreSQL 18 | ja |
| PostgreSQL 17 | ja (empfohlen) |
| PostgreSQL 16 | ja |
| PostgreSQL 15 | ja |
| PostgreSQL 14 | ja |
| PostgreSQL 13 und älter | nein |

Läuft unter Linux, Windows und in Docker, ebenso bei Cloud-Diensten wie Azure Database for PostgreSQL oder Amazon RDS. Dort ist das Einrichtungskonto der vom Dienst angelegte Administrator, nicht `postgres`.

### Linux (Debian/Ubuntu)

Das offizielle PGDG-Repository liefert aktuelle Versionen:

```bash
sudo apt install -y postgresql-common
sudo /usr/share/postgresql-common/pgdg/apt.postgresql.org.sh
sudo apt install -y postgresql-17
sudo -u postgres psql -c "\password postgres"     # Passwort für das Einrichtungskonto setzen
```

### Linux (RHEL/Rocky/Alma)

Repository laut <https://www.postgresql.org/download/linux/redhat/> einbinden, dann:

```bash
sudo dnf install -y postgresql17-server
sudo /usr/pgsql-17/bin/postgresql-17-setup initdb
sudo systemctl enable --now postgresql-17
sudo -u postgres psql -c "\password postgres"
```

### Windows

1. Installer von <https://www.postgresql.org/download/windows/> ausführen.
2. Dabei ein Passwort für den Benutzer `postgres` vergeben.
3. Der Dienst heißt danach `postgresql-x64-17`.
4. Die Konfiguration liegt unter `C:\Program Files\PostgreSQL\17\data\`.

### Docker (Produktion)

```yaml
services:
  postgres:
    image: postgres:17
    restart: unless-stopped
    environment:
      POSTGRES_PASSWORD_FILE: /run/secrets/pg_password
    secrets: [pg_password]
    ports: ["5432:5432"]
    volumes:
      - pgdata:/var/lib/postgresql/data
      - ./certs:/certs:ro            # für TLS, siehe Abschnitt 4
    command: >
      -c ssl=on -c ssl_cert_file=/certs/server.crt -c ssl_key_file=/certs/server.key
      -c password_encryption=scram-sha-256
secrets:
  pg_password:
    file: ./pg_password.txt
volumes:
  pgdata:
```

`server.key` muss im Container dem Benutzer `postgres` (UID 999) gehören und die Rechte `0600` haben, sonst startet PostgreSQL nicht:

```bash
sudo chown 999:999 certs/server.key && sudo chmod 600 certs/server.key
```

---

## 3. Netzwerk, Anmeldung (pg_hba.conf) und Firewall

### Auf Verbindungen lauschen

In `postgresql.conf`:

```ini
listen_addresses = '*'                 # oder gezielt die Server-IP
password_encryption = scram-sha-256    # Standard ab PostgreSQL 14
```

### Wer sich anmelden darf

In `pg_hba.conf` nur das Firmennetz zulassen, nur mit TLS (`hostssl`) und SCRAM:

```
# TYPE    DATABASE  USER  ADDRESS          METHOD
hostssl   itdesk    all   10.0.0.0/8       scram-sha-256
hostssl   itdesk    all   192.168.0.0/16   scram-sha-256
```

- Nach Änderungen neu laden: `SELECT pg_reload_conf();` oder den Dienst neu starten.
- Der Assistent hebt das allgemeine Verbindungsrecht auf (`REVOKE CONNECT … FROM PUBLIC`). Danach kommen nur IT-Desk-Benutzer und das Einrichtungskonto an die Datenbank.

### Firewall

TCP-Port **5432** nur aus den Netzen freigeben, in denen IT-Desk läuft.

- Linux: `sudo ufw allow from 10.0.0.0/8 to any port 5432 proto tcp`
- Windows:
  ```powershell
  New-NetFirewallRule -DisplayName "PostgreSQL" -Direction Inbound -Protocol TCP -LocalPort 5432 -RemoteAddress 10.0.0.0/8 -Action Allow
  ```

> Den Server **nicht direkt ins Internet** stellen. Für Außendienst VPN verwenden.

---

## 4. TLS (Verschlüsselung der Verbindung)

Die Inhalte sind ohnehin Ende-zu-Ende verschlüsselt. TLS schützt zusätzlich:

- die Anmeldung,
- die Metadaten,
- den Server vor untergeschobenen Gegenstellen.

IT-Desk kennt vier Modi:

| Modus in IT-Desk | Bedeutung |
|------------------|-----------|
| **Verschlüsselt, Zertifikat per Fingerabdruck** (empfohlen, Standard) | Funktioniert mit jedem Zertifikat, auch selbstsigniert. IT-Desk merkt sich den SHA-256-Fingerabdruck beim ersten Verbinden (aus dem Verbindungscode oder nach doppelter Bestätigung) und verbindet nicht, wenn er sich ändert. Nichts auf den Clients zu verteilen. |
| Verschlüsselt, Zertifikat über eigene Zertifizierungsstelle | Zertifikat muss von einer auf dem Client vertrauenswürdigen CA stammen und zum Servernamen passen. |
| Verschlüsselt, Zertifikat nicht prüfen | Schützt nicht vor einem Angreifer, der sich als Server ausgibt. Nicht empfohlen. |
| Unverschlüsselt | Nur für Tests auf `localhost`. |

Fingerabdruck eines Zertifikats auf dem Server anzeigen (zum Vergleichen mit der Anzeige in IT-Desk):

```bash
openssl x509 -in server.crt -noout -fingerprint -sha256
```

Mit eigener Firmen-CA: ein Zertifikat für den DNS-Namen des Servers, z. B. `db01.firma.local`.

- Die CA ist auf den Clients in der Regel schon vertrauenswürdig (Gruppenrichtlinie).
- In `postgresql.conf`:
  ```ini
  ssl = on
  ssl_cert_file = 'server.crt'   # inkl. Zwischenzertifikate
  ssl_key_file  = 'server.key'   # Rechte 0600, Eigentümer postgres
  ssl_min_protocol_version = 'TLSv1.2'
  ```

Selbstsigniertes Zertifikat für einen schnellen Test:

```bash
openssl req -new -x509 -days 825 -nodes -subj "/CN=db01.firma.local" \
  -addext "subjectAltName=DNS:db01.firma.local" -keyout server.key -out server.crt
chmod 600 server.key
```

Ein selbstsigniertes Zertifikat genügt für den Modus „Fingerabdruck“. Mit `-days 3650` hält es zehn Jahre; ein neues Zertifikat hat einen neuen Fingerabdruck, den jeder Client einmal bestätigen muss.

---

## 5. Einrichten mit dem Assistenten

Die meisten neuen Server sind leer. Der Assistent führt in drei Schritten durch die Einrichtung: **Server → Einrichtungskonto → Administrator**.
Mit **Zurück** kommst du jederzeit einen Schritt zurück.

1. IT-Desk starten.
   - Beim ersten Start: Kachel **PostgreSQL** → **Neue Team-Datenbank einrichten**.
   - Später: **Datenquelle → Hinzufügen → Neue Team-Datenbank einrichten** (oder **Team → Einrichten / aktualisieren**) oder im Verbinden-Dialog **Server einrichten …**.
2. **Server:** Name oder IP, Port (5432) und Datenbank (z. B. `itdesk`) eintragen. Existiert die Datenbank noch nicht, wird sie angelegt.
3. **Einrichtungskonto:** `postgres` oder ein anderer Superuser.
   - Alternativ geht der Eigentümer der Datenbank, wenn er `CREATEROLE` hat. Um die Datenbank neu anzulegen, braucht er zusätzlich `CREATEDB`.
   - Das Passwort wird nur für die Einrichtung verwendet und **nicht gespeichert**.
   - **Prüfen und weiter** prüft Version, Rechte und Zustand der Datenbank und wählt den nächsten Schritt selbst:
     leere oder fehlende Datenbank → Administrator anlegen, älterer Stand → [Aktualisieren](#9-updates-und-versionssperre),
     schon eingerichtet → wahlweise einen weiteren Administrator anlegen.
   - Darf das Konto nicht einrichten, sagt der Assistent warum und bietet das [SQL-Skript für den DBA](#6-alternative-sql-skript-für-den-dba) an.
4. **IT-Desk-Administrator:** ein eigenes Konto. Vorgeschlagen wird `admin.<dein Windows-Name>`. Der Würfel-Knopf erzeugt ein sicheres Passwort.
   - Erlaubte Zeichen: Kleinbuchstaben, Ziffern, `.`, `-` und `_`. Der Name beginnt mit einem Buchstaben.
   - Mit **Passwort auf diesem Gerät merken** bist du nach der Einrichtung und bei jedem Start direkt angemeldet.
5. **Einrichten** klicken. IT-Desk meldet sich danach direkt als Administrator an und erzeugt dabei den Team-Schlüssel.

Der Assistent darf erneut ausgeführt werden: Er spielt nur fehlende Schema-Stände ein, z. B. nach einem IT-Desk-Update. Bestehende Daten bleiben erhalten.

---

## 6. Alternative: SQL-Skript für den DBA

Wenn ein Datenbank-Administrator das Schema selbst einspielen soll:

1. Im Assistenten Server, Datenbank und Administrator ausfüllen.
2. **SQL-Skript für DBA speichern …** wählen.
   - Das Skript enthält nur den **SCRAM-Hash** des Administrator-Passworts, nicht das Passwort selbst.
3. Der DBA spielt es ein:
   ```bash
   createdb -h db01 -U postgres -E UTF8 -T template0 itdesk     # falls die Datenbank noch fehlt
   psql -h db01 -U postgres -d itdesk -f itdesk-setup-postgresql.sql
   ```
4. Danach in IT-Desk mit **Datenquelle → Hinzufügen → Team-Server verbinden** als Administrator anmelden. Dabei entsteht der Team-Schlüssel.

---

## 7. Benutzer, Rollen und Passwörter

Benutzer werden unter **Team → Benutzer & Rechte** verwaltet. Die Schaltflächen sehen nur Administratoren.

- **Anlegen:** Login, Anzeigename, Rolle und Startpasswort (wird vorgeschlagen).
  - Das Startpasswort wird **einmal angezeigt**. Gib es auf sicherem Weg weiter.
  - Bei der ersten Anmeldung muss der Benutzer ein eigenes Passwort festlegen.
- **Rolle ändern:** wirkt sofort, auch in bereits offenen Sitzungen.
  - Es bleibt immer mindestens ein Administrator.
  - Neue Administratoren müssen per Fingerabdruck bestätigt werden, siehe [Schutz vor untergeschobenen Schlüsseln](#schutz-vor-untergeschobenen-schlüsseln).
- **Passwort zurücksetzen** (z. B. vergessen):
  - Der Benutzer bekommt ein neues Startpasswort und ein neues Schlüsselpaar.
  - Sein altes Passwort ist danach wertlos.
  - Ein Administrator muss danach neu per Fingerabdruck bestätigt werden.
- **Entfernen:**
  - Löscht das Datenbank-Konto.
  - Erzeugt einen neuen Team-Schlüssel und verschlüsselt alle Einträge neu.
  - Ein früher abgegriffener Schlüssel nützt damit für den aktuellen Datenbestand nichts mehr.
- **Eigenes Passwort ändern:** **Einstellungen → Sicherheit → Passwort ändern …**.
  - Ändert Datenbank-Login und Schutz des persönlichen Schlüssels gemeinsam.
  - Der Server bekommt nur den SCRAM-Hash des abgeleiteten Login-Passworts, nie das Passwort selbst.

> **Kein Generalschlüssel:** Vergessen **alle** Administratoren ihr Passwort und gibt es keinen anderen Benutzer mehr, sind die Daten nicht wiederherstellbar. Lege deshalb mindestens **zwei Administratoren** an.

### Ordnerberechtigungen

Administratoren können Ordner auf bestimmte Gruppen und Benutzer beschränken, z. B. „Kunde A nur für die Techniker“.
Alles dazu steht in einem Fenster: **Team → Berechtigungen** (oder Rechtsklick auf einen oder mehrere markierte Ordner →
**Berechtigungen …**). Eingeschränkte Ordner tragen im Baum ein kleines Schloss (nur Administratoren sehen es).

Das Prinzip: **Ordner ohne Regel sehen alle** (laut ihrer Rolle). **Ordner mit Regel sehen nur Administratoren und wem du Zugriff gibst.**

- **Ordner:** Links stehen alle Ordner mit Regel. **„+ Ordner einschränken …“** legt eine neue Regel an; anfangs sehen den Ordner
  nur Administratoren. Rechts wählst du für jede Gruppe und jeden Benutzer **Kein**, **Lesen** oder **Ändern**.
  Die Rolle „Nur lesen“ kann nie ändern. Steht jemand direkt und über eine Gruppe drin, gilt das stärkere Recht.
- **Regel löschen:** das ✕ in der Liste oder „Regel löschen“. Der Ordner ist nach dem Speichern wieder für alle sichtbar.
- **Schnell vergeben:**
  - **Für alle: Kein Zugriff / Lesen / Ändern** setzt alle Gruppen und Benutzer des Ordners auf einmal.
  - **Rechte übernehmen von …** kopiert die Rechte eines anderen Ordners.
  - **Gleiche Rechte auch für Ordner …** schränkt einen weiteren Ordner mit genau diesen Rechten ein – beliebig oft hintereinander.
  - **Mehrere Ordner** im Baum markiert → Rechtsklick → Berechtigungen: Sie erscheinen als ein Eintrag, Speichern setzt bei allen dieselben Rechte.
- **Gruppen:** anlegen, umbenennen, Mitglieder festlegen, löschen (✕ in der Liste). Unter **Ordner dieser Gruppe** vergibst du
  die Stufe je Ordner direkt bei der Gruppe; **„+ Weiteren Ordner freigeben …“** schränkt einen Ordner ein und gibt ihn der Gruppe
  zum Lesen frei. Der Gruppenname ist mit dem Team-Schlüssel verschlüsselt; der Server kennt nur ID und Mitglieder. Wird eine
  Gruppe gelöscht, verschwinden ihre Freigaben, die Ordner bleiben eingeschränkt.
- **Nach Benutzer:** zeigt für einen Benutzer alle eingeschränkten Ordner mit „lesen und ändern“, „nur lesen“ oder
  „kein Zugriff“ und auf welchem Weg (direkt, über welche Gruppe, gesperrt durch welchen übergeordneten Ordner).
- Ohne Regeln führt das Fenster in drei Schritten durch den Einstieg. Unten steht, wie viele Änderungen noch offen sind;
  sie gelten erst nach **Speichern**.
- Die Einschränkung gilt für den Ordner **und alles darin**, auch für später angelegte Unterordner und Sitzungen. Ist ein übergeordneter Ordner ebenfalls eingeschränkt, gelten beide.
- Wer einen Ordner nicht sehen darf, bekommt ihn vom Server gar nicht geliefert; er verschwindet auch aus seiner lokalen Kopie.
- Einen Ordner, in dem etwas liegt, das der Benutzer nicht ändern darf, kann er nicht löschen.
- Wird ein Benutzer entfernt, verschwindet er aus allen Berechtigungen und Gruppen. Der Ordner bleibt eingeschränkt und wird nicht plötzlich für alle sichtbar.
- **SSH-Schlüssel der Bibliothek** stehen zunächst allen Benutzern zur Verfügung. Unter **Werkzeuge → SSH-Schlüssel** lässt sich
  ein Schlüssel bei „Sichtbar für“ einem Ordner zuordnen. Dann gelten dessen Berechtigungen: Wer den Ordner nicht sehen darf,
  bekommt den Schlüssel vom Server nicht geliefert und kann auch keinen in den Ordner legen.

**Wichtig zur Verschlüsselung:** Alle Benutzer einer Datenquelle teilen sich einen Team-Schlüssel. Die Ordnerberechtigung wird vom
**Server** durchgesetzt, nicht durch eigene Schlüssel pro Ordner. Ein Benutzer, der zusätzlich direkten Zugriff auf die Datenbank
oder eine Sicherung hätte, könnte die Inhalte mit seinem Schlüssel also entschlüsseln. Gehören Daten so getrennt, dass das nicht
passieren darf, eine **eigene Datenquelle** (eigene Datenbank) dafür anlegen. Was jemand vor der Einschränkung schon gesehen hat,
kann er sich gemerkt haben – bei Bedarf die betroffenen Passwörter ändern.

### Protokoll

**Team → Protokoll** (nur Administratoren) zeigt, wer wann was geändert hat: Sitzungen, Ordner, Bibliothek, Benutzer und
Berechtigungen, neueste zuerst, 100 Einträge pro Seite. Filter nach Benutzer, Bereich und Zeitraum.

**Verbindungsprotokoll** (ab Schema-Stand 7 bzw. 6 bei SQL Server): Jedes Öffnen einer Sitzung landet als „verbunden“ im selben
Protokoll und damit in der Hash-Kette, Bereich „Verbindungen“. Für eine einzelne Sitzung: Rechtsklick → **Verbindungsprotokoll …**.

- Als Konto steht immer der angemeldete Datenbankbenutzer. Fremde Namen lassen sich nicht eintragen.
- Protokolliert wird das Öffnen in IT-Desk, nicht die Dauer der Sitzung und nicht, was darin passiert.
- Offline geöffnete Sitzungen trägt IT-Desk nach, sobald der Server wieder erreichbar ist (dann mit der Uhrzeit des Nachtragens).
  Wird IT-Desk vorher beendet, fehlen sie.
- Ältere IT-Desk-Versionen protokollieren nicht, werden aber nicht ausgesperrt.

- Die Einträge schreibt der Server selbst (Trigger), sie lassen sich vom Client nicht unterdrücken.
- Der Server kennt nur IDs. Die Namen ergänzt IT-Desk aus der lokalen Kopie; für gelöschte Einträge steht dort die ID.
- Das Protokoll wächst unbegrenzt. Wer alte Einträge entfernen will, löscht mit dem Einrichtungskonto nur die **ältesten** Zeilen
  (z. B. `DELETE FROM itdesk.audit WHERE seq <= 10000`). Lücken mittendrin meldet IT-Desk als Manipulation.
- **Manipulationsschutz (Hash-Kette):** Jede Zeile trägt eine laufende Nummer und einen SHA-256-Wert über die vorherige Zeile und
  den eigenen Inhalt. Beim Öffnen des Protokolls prüft IT-Desk die ganze Kette und merkt sich den letzten Stand auf diesem Rechner.
  Ändert oder löscht jemand mit direktem Datenbankzugriff Einträge, erscheint ein roter Hinweis – auch dann, wenn er die Kette
  danach neu berechnet hat (sofern dieser Rechner das Protokoll vorher schon einmal geprüft hatte).

Technisch: Tabellen `itdesk.acl_folders` (eingeschränkte Ordner), `itdesk.acl_members` (Benutzer, `can_edit`), `itdesk.acl_groups` (Gruppen, `can_edit`) sowie `itdesk.groups` und `itdesk.group_members`, zusätzliche
**einschränkende** RLS-Richtlinien auf `folders` und `entries` über die Funktion `itdesk.acl_denied()`. Jede Änderung, die die
Sichtbarkeit verschiebt (Berechtigung, Verschieben von Ordnern oder Sitzungen), erhöht `itdesk.acl_state.stamp`; die Clients
holen dann einmal vollständig neu ab.

---

## 8. Sicherung und Wiederherstellung

**Aus IT-Desk heraus:** **Datenquelle → Sicherung erstellen** schreibt den gesamten Inhalt (Sitzungen samt Passwörtern und
Einmalcodes, Ordner, SSH-Schlüssel, Anhänge, Regelsets) in eine eigene `.itdesk`-Datei mit eigenem Passwort.

- **Nur Administratoren und nur mit Verbindung.** Bevor die Sicherung beginnt, trägt IT-Desk sie im Protokoll des Servers ein
  (Bereich „Sicherungen“). Klappt das nicht, gibt es keine Sicherung. Offline oder mit „Offline arbeiten“ ist der Knopf gesperrt.
- **Die anderen Administratoren werden gewarnt:** Beim nächsten Abgleich zeigt IT-Desk ihnen, wer wann eine Sicherung gezogen oder
  eingespielt hat, mit Knopf zum Protokoll. Auch das Einspielen in eine Team-Datenbank wird so protokolliert.
- Grenze: Jeder Benutzer sieht die Sitzungen, die er öffnen darf, auch im Klartext. Abschreiben oder einzeln kopieren kann IT-Desk
  nicht verhindern. Die Sperre verhindert die bequeme Komplettkopie ohne Spur.

- Die Sicherung lässt sich in IT-Desk wie jede Datei öffnen.
- **Datenquelle → Sicherung einspielen** überträgt sie in eine **leere** Datenquelle, z. B. einen neu eingerichteten Server.
  Die IDs bleiben gleich, Verweise (Jump-Host, Schlüssel, Regelsets) stimmen also weiter.
- Nicht enthalten: Benutzer, Rollen, Ordnerberechtigungen und das Protokoll. Die legst du auf dem neuen Server neu an.

**Auf Datenbankebene** regelmäßig sichern, z. B. täglich per Cron oder Aufgabenplanung:

```bash
pg_dump -h db01 -U postgres -Fc -f itdesk-$(date +%F).dump itdesk
```

Wiederherstellen in eine leere Datenbank:

```bash
createdb -h db01 -U postgres -E UTF8 -T template0 itdesk
pg_restore -h db01 -U postgres -d itdesk itdesk-2026-12-01.dump
```

- Rollen sind serverweit und **nicht** im `pg_dump` einer einzelnen Datenbank enthalten.
- Beim Umzug auf einen neuen Server deshalb zusätzlich `pg_dumpall --roles-only` sichern und zuerst einspielen.
- Die Sicherungen enthalten nur verschlüsselte Inhalte. Trotzdem sicher aufbewahren: Ein Angreifer könnte offline Passwörter durchprobieren. Argon2id mit 64 MiB macht das teuer, aber nicht unmöglich.
- **Sicherungen aus der Zeit vor dem Umstieg auf die [quantensicheren Verfahren](#quantensichere-verfahren)** enthalten den
  Team-Schlüssel nur klassisch (X25519) verpackt. Wer eine solche Sicherung hat und künftig X25519 brechen kann, liest alles, was
  bis dahin gespeichert war. Spätere Daten schützt der automatische Schlüsselwechsel.
  - Alte Sicherungen nach dem Umstieg löschen oder genauso sicher verwahren wie die Zugänge selbst.
  - Zugänge, die besonders lange geheim bleiben müssen, nach dem Umstieg ändern.
- Eine nach dem Umstieg zurückgespielte **ältere** Sicherung erkennt IT-Desk: Rechner, die den neueren Stand kannten, verbinden
  sich nicht und melden das. Nur verbinden, wenn das Zurückspielen gewollt war (Anmeldefenster: „neuem Schlüssel vertrauen“).

---

## 9. Updates und Versionssperre

- Neue IT-Desk-Versionen bringen bei Bedarf neue **Schema-Stände** mit (Tabelle `itdesk.migrations`).
- **Geführt aktualisieren:** Meldest du dich an einer Datenbank mit älterem Stand an, öffnet IT-Desk direkt den Assistenten
  **Datenbank aktualisieren**:
  1. Einrichtungskonto (`postgres` bzw. `sa`) und Passwort eingeben, **Prüfen und weiter**.
  2. Der Assistent listet jede Änderung auf, die eingespielt wird, und sagt, ob ältere IT-Desk-Versionen danach noch arbeiten können.
  3. **Jetzt aktualisieren.** Alles läuft in einer Transaktion: Schlägt etwas fehl, bleibt die Datenbank unverändert.
  4. Danach bist du automatisch mit deinem eigenen Konto angemeldet.
- Ohne Anmeldeversuch geht dasselbe über **Team → Einrichten / aktualisieren**: Der Assistent erkennt den älteren Stand selbst.
- Hat inzwischen ein Kollege aktualisiert, meldet der Assistent nur „aktuell“ und meldet dich an.
- Schema-Stand 2 ergänzt die Spalte `txid` (Abgleich für die lokale Kopie). Ein Update ist dafür nötig; Daten bleiben unverändert.
- Schema-Stand 3 bringt die [Ordnerberechtigungen](#ordnerberechtigungen). Ältere IT-Desk-Versionen werden danach **ausgesperrt**
  (sie würden verborgene Ordner in ihrer lokalen Kopie behalten). Deshalb zuerst alle Clients aktualisieren, dann die Datenbank.
- Schema-Stand 6 bringt die [quantensicheren Verfahren](#quantensichere-verfahren). Ältere IT-Desk-Versionen werden ebenfalls
  **ausgesperrt** (sie würden den Team-Schlüssel wieder klassisch verpacken). Sie öffnen nur noch ihre lokale Kopie, nur lesend.
- Schema-Stand 7 (SQL Server: 6) bringt das [Verbindungsprotokoll](#protokoll). Ältere Clients bleiben zugelassen, protokollieren
  aber nicht. Neue Clients verbinden sich erst, wenn die Datenbank aktualisiert ist.
- Schema-Stand 8 (SQL Server: 7) bringt die **Gruppen** für [Ordnerberechtigungen](#ordnerberechtigungen). Ältere Clients bleiben
  zugelassen; ihre Benutzer bekommen Gruppenfreigaben trotzdem, weil der Server sie durchsetzt. Ein älterer Admin-Client zeigt
  Gruppen nicht an, lässt sie beim Speichern aber stehen. Neue Clients verbinden sich erst, wenn die Datenbank aktualisiert ist.

Ältere Programmversionen werden ausgesperrt, sobald die Datenbank eine neuere verlangt:

- Jeder Client meldet beim Verbinden seinen Schema-Stand.
- Ist er zu alt, sieht er dank Row-Level-Security **keine** Daten und kann nichts beschädigen.
- Die Meldung lautet dann „Bitte IT-Desk aktualisieren“.

Mehr dazu in [UPDATES.md](UPDATES.md).

---

## 10. Testserver mit Docker (Entwicklung)

Für Entwicklung und Tests liegt unter `tools/dev-postgres/` eine fertige Konfiguration. Sie ist **nicht für den Produktivbetrieb**: kein TLS, nur auf `127.0.0.1` erreichbar.

1. Datei `tools/dev-postgres/.env` mit einer Zeile `POSTGRES_PASSWORD=<zufälliges Passwort>` anlegen. Die Datei ist in `.gitignore`.
2. Container starten:
   ```powershell
   docker compose -f tools/dev-postgres/docker-compose.yml up -d
   ```
3. In IT-Desk **Datenquelle → Hinzufügen → Neue Team-Datenbank einrichten** (oder **Team → Einrichten / aktualisieren**) wählen:
   - Server `localhost`, Port `55432`, Datenbank `itdesk`
   - Verbindung „Unverschlüsselt“
   - Einrichtungskonto `postgres` mit dem Passwort aus `.env`

Integrationstests gegen diesen Server:

```powershell
$env:ITDESK_TEST_PG = "1"; dotnet test tests/ITDesk.Core.Tests --filter PgDataSourceTests
```

Jeder Test legt eine eigene Datenbank mit eigenen Rollen an und räumt sie danach wieder ab.

Zurücksetzen (**alle Daten weg**):

```powershell
docker compose -f tools/dev-postgres/docker-compose.yml down -v
```

---

## 11. Fehlerbehebung

| Meldung | Ursache / Lösung |
|---------|------------------|
| „Der Datenbankserver … ist nicht erreichbar.“ | Name/Port falsch, Dienst aus, Firewall, `listen_addresses`. Test mit `Test-NetConnection db01 -Port 5432`. |
| „Der Server lässt diese Anmeldung nicht zu (pg_hba.conf)“ | Kein passender `hostssl`-/`host`-Eintrag für Netz, Datenbank oder Benutzer, siehe Abschnitt 3. |
| „Die verschlüsselte Verbindung … Zertifikat ist nicht vertrauenswürdig“ | Modus „Fingerabdruck“ wählen oder die CA auf dem Client importieren, siehe Abschnitt 4. |
| „Das Zertifikat des Servers hat sich geändert“ | Nur bestätigen, wenn das Zertifikat bewusst getauscht wurde (Fingerabdruck auf dem Server vergleichen). Sonst nicht verbinden. |
| „… unterstützt keine verschlüsselte Verbindung (TLS)“ | `ssl = on` fehlt. Nur für Tests: Modus „Unverschlüsselt“. |
| „IT-Desk ist in der Datenbank … noch nicht eingerichtet“ | Assistent ausführen (Abschnitt 5). |
| „Für das Konto … ist in IT-Desk noch kein Zugang eingerichtet“ | Das Datenbank-Konto existiert, wurde aber nicht über IT-Desk angelegt. Ein Administrator legt den Benutzer unter Benutzer & Rechte an. |
| „Bitte nicht mit einem Superuser anmelden …“ | Für die tägliche Arbeit den IT-Desk-Administrator verwenden, nicht `postgres`. |
| „Diese Datenbank erfordert eine neuere IT-Desk-Version“ | IT-Desk aktualisieren (Hilfe → Nach Updates suchen). |
| „Die Datenbank muss einmal aktualisiert werden“ | Der Assistent öffnet sich von selbst. Einrichtungskonto eingeben, **Jetzt aktualisieren**. |
| „… wurde inzwischen von jemand anderem geändert“ | Normal bei gleichzeitigem Bearbeiten. Die Ansicht wird neu geladen; Änderung erneut vornehmen. |
| „Auf dem Server gibt es bereits ein Konto …“ | Login-Namen sind serverweit. Anderen Namen wählen. |
