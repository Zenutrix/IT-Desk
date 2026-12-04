# Team-Server einrichten (Microsoft SQL Server)

IT-Desk kann seine Daten statt in einer `.itdesk`-Datei auf einem **Microsoft SQL Server** ablegen, den sich ein Team teilt.
Funktionsumfang und Sicherheit sind dieselben wie beim [PostgreSQL-Server](SERVER-SETUP.md): Ende-zu-Ende-Verschlüsselung,
eigenes Konto und Rechte pro Benutzer, lokale Kopie für den Offline-Betrieb.

**Kurzfassung:**

1. SQL Server 2016 SP1 oder neuer bereitstellen (auch Express), TCP aktivieren, gemischte Authentifizierung einschalten.
2. In IT-Desk beim ersten Start **SQL Server → Neue Team-Datenbank einrichten** wählen (später: **Datei → Team-Server einrichten …**, Datenbankserver „Microsoft SQL Server“).
3. Einrichtungskonto `sa` (oder ein anderes sysadmin-Konto) angeben. Der Assistent legt Datenbank, Schema, Rollen und den ersten Administrator an.
4. Als Administrator weitere Benutzer anlegen: **Extras → Benutzer & Rechte …**.

---

## Inhalt

1. [Unterstützte Versionen](#1-unterstützte-versionen)
2. [Was auf dem Server angelegt wird](#2-was-auf-dem-server-angelegt-wird)
3. [SQL Server vorbereiten](#3-sql-server-vorbereiten)
4. [TLS (Verschlüsselung der Verbindung)](#4-tls-verschlüsselung-der-verbindung)
5. [Einrichten mit dem Assistenten](#5-einrichten-mit-dem-assistenten)
6. [Alternative: Skript für den DBA](#6-alternative-skript-für-den-dba)
7. [Benutzer, Rollen und Passwörter](#7-benutzer-rollen-und-passwörter)
8. [Sicherung und Wiederherstellung](#8-sicherung-und-wiederherstellung)
9. [Testserver mit Docker (Entwicklung)](#9-testserver-mit-docker-entwicklung)
10. [Fehlerbehebung](#10-fehlerbehebung)

---

## 1. Unterstützte Versionen

| Version | Unterstützt |
|---------|-------------|
| SQL Server 2025 | ja |
| SQL Server 2022 | ja (empfohlen) |
| SQL Server 2019 | ja |
| SQL Server 2017 | ja |
| SQL Server 2016 **SP1** oder neuer | ja |
| SQL Server 2014 und älter | nein |
| Azure SQL Database | nein (keine serverweite Konfiguration möglich) |

**Editionen:** Express, Standard, Enterprise und Developer, unter **Windows, Linux und in Docker**.
Ab 2016 SP1 hat auch Express alle benötigten Funktionen: Row-Level-Security, Snapshot-Isolation und eigenständige Datenbanken.
Express begrenzt eine Datenbank auf 10 GB. Das reicht für IT-Desk bei Weitem, denn auch große Bestände mit Tausenden Sitzungen brauchen nur wenige MB.

Die Developer-Edition ist **nur für Entwicklung und Tests** lizenziert, nicht für den Produktivbetrieb.

---

## 2. Was auf dem Server angelegt wird

- Eine **eigenständige Datenbank** (Contained Database, `CONTAINMENT = PARTIAL`), z. B. `itdesk`.
  - Die IT-Desk-Benutzer sind **Datenbankbenutzer mit Passwort**. Sie existieren nur in dieser Datenbank und haben keinen Server-Login.
  - Wer nur auf IT-Desk zugreifen soll, sieht also keine anderen Datenbanken auf dem Server.
- Die Server-Einstellung `contained database authentication = 1`. Sie ist nötig, damit sich die Datenbankbenutzer anmelden können.
- `ALLOW_SNAPSHOT_ISOLATION ON` für die Datenbank. Damit sieht jede Abfrage einen stimmigen Stand, auch während andere schreiben.
- Das Schema `itdesk` mit:
  - Tabellen für den verschlüsselten Datenbestand, die Benutzer und das Protokoll.
  - Rollen `itdesk_readonly`, `itdesk_user` und `itdesk_admin`.
  - Row-Level-Security und gespeicherten Prozeduren für die Benutzerverwaltung.

Inhalte wie Hosts, Benutzernamen und Passwörter der Sitzungen landen **nur verschlüsselt** auf dem Server.
Der Datenbank-Administrator sieht Ordnernamen und Struktur ebenfalls nur verschlüsselt.

---

## 3. SQL Server vorbereiten

### Gemischte Authentifizierung

IT-Desk meldet sich mit Benutzername und Passwort an. Windows-Anmeldung wird nicht verwendet.
Im SQL Server Management Studio (SSMS):

1. Rechtsklick auf den Server → **Eigenschaften** → **Sicherheit**.
2. **SQL Server- und Windows-Authentifizierungsmodus** wählen.
3. Den Dienst neu starten.

Für das Einrichtungskonto `sa` muss die Anmeldung aktiviert sein und ein sicheres Passwort haben.
Alternativ geht jedes andere Konto mit der Serverrolle **sysadmin**.

### TCP/IP und fester Port

IT-Desk verbindet sich immer per TCP mit `Server,Port` und nutzt nicht den SQL Server Browser.

- **SQL Server-Konfigurations-Manager** → **SQL Server-Netzwerkkonfiguration** → **Protokolle für <Instanz>** → **TCP/IP aktivieren**.
- **Benannte Instanzen** (z. B. `SQLEXPRESS`) verwenden sonst einen wechselnden Port. Unter **TCP/IP → IP-Adressen → IPAll** einen festen **TCP-Port** eintragen, z. B. `1433`, und **Dynamische TCP-Ports** leeren.
- Dienst neu starten.

### Firewall

Den Port (Standard 1433) nur für die Netze freigeben, aus denen IT-Desk zugreift:

```powershell
New-NetFirewallRule -DisplayName "SQL Server (IT-Desk)" -Direction Inbound -Protocol TCP -LocalPort 1433 -RemoteAddress 10.0.0.0/8 -Action Allow
```

Unter Linux z. B. mit `ufw allow from 10.0.0.0/8 to any port 1433 proto tcp`.

---

## 4. TLS (Verschlüsselung der Verbindung)

SQL Server verschlüsselt die Verbindung, sobald der Client es verlangt. IT-Desk bietet drei Modi:

| Modus in IT-Desk | Bedeutung |
|------------------|-----------|
| **Verschlüsselt, Zertifikat prüfen** (empfohlen) | Das Zertifikat muss zum Servernamen passen und von einer vertrauenswürdigen Zertifizierungsstelle stammen, z. B. der Firmen-CA. |
| **Verschlüsselt, Zertifikat nicht prüfen** | Verschlüsselt, aber ohne Prüfung. Für das selbstsignierte Standardzertifikat von SQL Server. Schützt nicht gegen einen Angreifer im Netz, der sich als Server ausgibt. |
| **Unverschlüsselt** | Nur für Tests auf `localhost`. Die Inhalte bleiben trotzdem Ende-zu-Ende verschlüsselt, aber die Anmeldung ist mitlesbar. |

Eigenes Zertifikat einbinden: **SQL Server-Konfigurations-Manager** → **Protokolle für <Instanz>** → **Eigenschaften** → Registerkarte **Zertifikat**.
Ab SQL Server 2022 kann dort auch **Verschlüsselung erzwingen** gesetzt werden.
Unter Linux: `mssql-conf set network.tlscert` und `network.tlskey`, siehe Microsoft-Dokumentation „Verschlüsseln von Verbindungen mit SQL Server für Linux“.

---

## 5. Einrichten mit dem Assistenten

1. IT-Desk starten.
   - Beim ersten Start: Kachel **SQL Server** → **Neue Team-Datenbank einrichten**.
   - Später: **Datei → Team-Server einrichten …**, oben als Datenbankserver **Microsoft SQL Server** wählen.
2. **Server:** Name oder IP, Port (1433) und Datenbank (z. B. `itdesk`). Fehlt die Datenbank, wird sie angelegt.
3. **Einrichtungskonto:** `sa` oder ein anderes sysadmin-Konto.
   - Es wird nur für die Einrichtung verwendet und **nicht gespeichert**.
   - **Verbindung prüfen** zeigt vorab Version, Rechte und Zustand der Datenbank.
4. **IT-Desk-Administrator:** ein eigenes Konto. Vorgeschlagen wird `admin.<dein Windows-Name>`. Der Würfel-Knopf erzeugt ein sicheres Passwort.
   - Erlaubte Zeichen: Kleinbuchstaben, Ziffern, `.`, `-` und `_`. Der Name beginnt mit einem Buchstaben.
   - Das Passwort muss der Kennwortrichtlinie des Servers genügen, falls diese aktiv ist.
   - Mit **Passwort auf diesem Gerät merken** bist du nach der Einrichtung direkt angemeldet.
5. **Einrichten** klicken. IT-Desk meldet sich danach als Administrator an und erzeugt dabei den Team-Schlüssel.

Der Assistent darf erneut ausgeführt werden, z. B. nach einem IT-Desk-Update. Er spielt nur fehlende Schema-Stände ein, bestehende Daten bleiben erhalten.

---

## 6. Alternative: Skript für den DBA

Wenn ein Datenbank-Administrator selbst einspielen soll:

1. Im Assistenten Server, Datenbank und Administrator ausfüllen.
2. **SQL-Skript für DBA speichern …** wählen. Es entsteht `itdesk-setup-sqlserver.sql`.
   - SQL Server nimmt für Datenbankbenutzer keine Passwort-Hashes an. Das Skript enthält deshalb **kein Passwort**. Es wird beim Ausführen als Variable übergeben.
3. Der DBA spielt das Skript als sysadmin ein:
   ```powershell
   sqlcmd -S db01,1433 -U sa -C -i itdesk-setup-sqlserver.sql -v ITDESK_ADMIN_PASSWORD="<Passwort des IT-Desk-Administrators>"
   ```
   - In SSMS geht es im **SQLCMD-Modus** (Menü Abfrage), mit `:setvar ITDESK_ADMIN_PASSWORD "…"` am Anfang.
   - `-C` vertraut dem Serverzertifikat. Mit geprüftem Zertifikat weglassen.
4. Danach in IT-Desk mit **Datei → Team-Server hinzufügen …** als Administrator anmelden. Dabei entsteht der Team-Schlüssel.

---

## 7. Benutzer, Rollen und Passwörter

Benutzer verwaltet ein IT-Desk-Administrator in **Extras → Benutzer & Rechte …**. Rechte auf dem SQL Server selbst braucht er dafür nicht.

| Rolle | Darf |
|-------|------|
| Nur lesen | Sitzungen sehen und verbinden |
| Bearbeiten | zusätzlich Ordner und Sitzungen anlegen, ändern, löschen |
| Administrator | zusätzlich Benutzer anlegen, Rollen ändern, Passwörter zurücksetzen, Benutzer entfernen |

- Neue Benutzer bekommen ein Startpasswort und legen bei der ersten Anmeldung ein eigenes fest.
- Entfernt ein Administrator einen Benutzer, wird der Team-Schlüssel erneuert. Alte Kopien sind dann nicht mehr lesbar.
- Ein vergessenes Passwort setzt ein Administrator zurück. Der Benutzer bekommt dabei einen neuen persönlichen Schlüssel.

Die Rechte werden **auf dem Server** durchgesetzt: Rollen, Row-Level-Security und Prozeduren mit geprüften Rechten.
Eine manipulierte IT-Desk-Version kann sie nicht umgehen.

---

## 8. Sicherung und Wiederherstellung

Die Datenbank wie jede andere sichern, z. B. mit einem Wartungsplan oder:

```sql
BACKUP DATABASE [itdesk] TO DISK = N'D:\Backup\itdesk.bak' WITH COMPRESSION, CHECKSUM;
```

- Die Sicherung enthält die Benutzer (Contained Database). Sie lässt sich auf einem anderen Server wiederherstellen, ohne Logins nachzuziehen.
- Auf dem Zielserver muss `contained database authentication` aktiv sein (Assistent einmal ausführen oder `sp_configure`).
- Inhalte sind Ende-zu-Ende verschlüsselt. Die Sicherung ist ohne die Passwörter der Benutzer nicht lesbar.

---

## 9. Testserver mit Docker (Entwicklung)

Unter `tools/dev-mssql/` liegt eine fertige Konfiguration mit der Developer-Edition. Sie ist **nicht für den Produktivbetrieb**: nur auf `127.0.0.1` erreichbar, selbstsigniertes Zertifikat.

1. Datei `tools/dev-mssql/.env` mit einer Zeile `MSSQL_SA_PASSWORD=<zufälliges Passwort>` anlegen. Das Passwort braucht mindestens 8 Zeichen mit Groß- und Kleinbuchstaben und Ziffern. Die Datei ist in `.gitignore`.
2. Container starten (lädt beim ersten Mal das Image von Microsoft, ca. 1,5 GB):
   ```powershell
   docker compose -f tools/dev-mssql/docker-compose.yml up -d
   ```
3. In IT-Desk **Datei → Team-Server einrichten …** wählen:
   - Datenbankserver „Microsoft SQL Server“
   - Server `localhost`, Port `51433`, Datenbank `itdesk`
   - Verbindung „Verschlüsselt, Zertifikat nicht prüfen“
   - Einrichtungskonto `sa` mit dem Passwort aus `.env`

Integrationstests gegen diesen Server:

```powershell
$env:ITDESK_TEST_MSSQL = "1"; dotnet test tests/ITDesk.Core.Tests --filter SqlDataSourceTests
```

Jeder Test legt eine eigene Datenbank an und löscht sie danach wieder.

Zurücksetzen (**alle Daten weg**):

```powershell
docker compose -f tools/dev-mssql/docker-compose.yml down -v
```

---

## 10. Fehlerbehebung

| Meldung | Ursache / Lösung |
|---------|------------------|
| „Der Datenbankserver … ist nicht erreichbar.“ | Name oder Port falsch, TCP/IP aus, kein fester Port bei benannter Instanz, Firewall. Test mit `Test-NetConnection db01 -Port 1433`. |
| „Benutzername oder Passwort ist falsch“ beim Einrichtungskonto | Gemischte Authentifizierung aus oder `sa` deaktiviert, siehe Abschnitt 3. |
| „… Zertifikat ist nicht vertrauenswürdig“ | CA auf dem Client importieren oder Modus „Zertifikat nicht prüfen“ wählen, siehe Abschnitt 4. |
| „… ist zu alt; IT-Desk benötigt SQL Server 2016 SP1 oder neuer“ | Server aktualisieren. Bei 2016 das Service Pack 1 oder neuer einspielen. |
| „… darf keine anlegen (sysadmin nötig – oder das Skript für den DBA)“ | Ein sysadmin-Konto verwenden oder das Skript aus Abschnitt 6. |
| „IT-Desk ist in der Datenbank … noch nicht eingerichtet“ | Assistent ausführen (Abschnitt 5). |
| „Das Passwort erfüllt die Kennwortrichtlinie des SQL Servers nicht …“ | Länger oder komplexer wählen. Die Richtlinie kommt von Windows bzw. `mssql-conf`. |
| „Diese Datenbank erfordert eine neuere IT-Desk-Version“ | IT-Desk aktualisieren (Hilfe → Nach Updates suchen). |
| „Die Datenbank hat einen älteren Schema-Stand“ | Assistent mit dem Einrichtungskonto erneut ausführen. |
| „… wurde inzwischen von jemand anderem geändert“ | Normal bei gleichzeitigem Bearbeiten. Die Ansicht wird neu geladen. Die Änderung danach erneut vornehmen. |
| „Diesen Benutzer gibt es bereits.“ | Anderen Namen wählen. |
