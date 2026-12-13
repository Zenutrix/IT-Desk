# Windows-Server einrichten

Unter Windows Server richtest du die Datenbank mit dem grafischen Installer ein. Diese Anleitung geht jeden Schritt
durch, inklusive aller Befehle. Dauer: etwa 30 Minuten. Einfacher und schneller ist ein
[Linux-Server mit dem Einrichtungsskript](Linux-Server-einrichten.md), auch als kleine VM auf eurem Hyper-V oder VMware.

## Was du brauchst

| Was | Hinweis |
|---|---|
| Windows Server | 2019, 2022 oder 2025, mit allen Updates |
| Rechte | Ein Konto mit Administratorrechten auf dem Server |
| Netz | Der Server ist von den Arbeitsplätzen aus erreichbar (Büro, VPN oder Außenstelle) |

Befehle in dieser Anleitung gibst du in **PowerShell als Administrator** ein: Startmenü → „PowerShell“ tippen →
Rechtsklick → **Als Administrator ausführen**.

Welche Datenbank? Nimm **PostgreSQL**, wenn es keinen Grund dagegen gibt. SQL Server lohnt sich, wenn ihr ihn ohnehin
betreibt und sichert.

## PostgreSQL

### Schritt 1: PostgreSQL installieren

1. Den Installer von [postgresql.org/download/windows](https://www.postgresql.org/download/windows/) laden (Version 17).
2. Installer starten. Komponenten: **PostgreSQL Server** und **Command Line Tools** reichen.
3. Ein langes, zufälliges Passwort für das Konto `postgres` wählen und im Passwortmanager ablegen.
4. Port `5432` übernehmen. Stack Builder am Ende nicht starten.

### Schritt 2: Zertifikat erzeugen

PostgreSQL braucht für verschlüsselte Verbindungen ein Zertifikat. Dieser Befehl erzeugt eines (10 Jahre gültig) und legt
es in das Datenverzeichnis:

```powershell
$data = "C:\Program Files\PostgreSQL\17\data"
$cert = New-SelfSignedCertificate -DnsName $env:COMPUTERNAME, "$env:COMPUTERNAME.$env:USERDNSDOMAIN" `
  -CertStoreLocation Cert:\LocalMachine\My -KeyExportPolicy Exportable -NotAfter (Get-Date).AddYears(10) `
  -KeyAlgorithm RSA -KeyLength 3072
# Zertifikat und Schlüssel als PEM-Dateien schreiben
$pem = { param($b, $t) "-----BEGIN $t-----`n" + [Convert]::ToBase64String($b, 'InsertLineBreaks') + "`n-----END $t-----`n" }
Set-Content "$data\server.crt" (& $pem $cert.RawData "CERTIFICATE") -Encoding ascii -NoNewline
$key = [System.Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
Set-Content "$data\server.key" (& $pem $key.ExportPkcs8PrivateKey() "PRIVATE KEY") -Encoding ascii -NoNewline
```

`ExportPkcs8PrivateKey` braucht PowerShell 7. In Windows PowerShell 5.1 gibt es den Befehl nicht: dann vorher
PowerShell 7 installieren (`winget install Microsoft.PowerShell`) oder das Zertifikat mit `openssl` erzeugen, wie in
[SERVER-SETUP.md](../SERVER-SETUP.md) beschrieben.

### Schritt 3: Verschlüsselung und Zugriff einstellen

`C:\Program Files\PostgreSQL\17\data\postgresql.conf` im Editor öffnen (als Administrator) und diese Zeilen setzen:

```text
listen_addresses = '*'
ssl = on
ssl_min_protocol_version = 'TLSv1.2'
password_encryption = scram-sha-256
```

Dann in `pg_hba.conf` (gleicher Ordner) am Ende eine Zeile je erlaubtem Netz, nur verschlüsselt:

```text
hostssl all all 10.0.0.0/24 scram-sha-256
hostssl all all 10.8.0.0/24 scram-sha-256
```

`10.0.0.0/24` durch euer Büronetz ersetzen, `10.8.0.0/24` durch das VPN-Netz. Von überall (nur mit Firewall vor dem
Server): `0.0.0.0/0`.

### Schritt 4: Firewall öffnen und neu starten

```powershell
New-NetFirewallRule -DisplayName "IT-Desk PostgreSQL" -Direction Inbound -Protocol TCP -LocalPort 5432 `
  -RemoteAddress 10.0.0.0/24, 10.8.0.0/24 -Action Allow
Restart-Service postgresql-x64-17
```

Weiter mit [Fingerabdruck und Verbindungscode](#fingerabdruck-und-verbindungscode).

## Microsoft SQL Server

### Schritt 1: SQL Server installieren

1. [SQL Server 2022 Express](https://www.microsoft.com/de-de/sql-server/sql-server-downloads) laden und starten,
   **Benutzerdefiniert** wählen.
2. **Neue eigenständige SQL Server-Installation**, Funktion **Datenbank-Engine-Dienste**.
3. Authentifizierung: **Gemischter Modus**. Ein langes, zufälliges Passwort für `sa` wählen und im Passwortmanager ablegen.

### Schritt 2: TCP und Verschlüsselung einschalten

1. **SQL Server-Konfigurations-Manager** öffnen → **SQL Server-Netzwerkkonfiguration** → **Protokolle für SQLEXPRESS**.
2. **TCP/IP** → **Aktiviert: Ja**. Reiter **IP-Adressen** → ganz unten **IPAll**: **TCP-Port** `1433`, **Dynamische
   TCP-Ports** leer.
3. Rechtsklick auf **Protokolle für SQLEXPRESS** → **Eigenschaften** → **Verschlüsselung erzwingen: Ja**.
   Ohne eigenes Zertifikat verwendet SQL Server sein selbst erzeugtes. Das reicht, IT-Desk prüft es über den
   Fingerabdruck. Ein eigenes Zertifikat wählst du im Reiter **Zertifikat**.
4. Dienst neu starten:

```powershell
Restart-Service 'MSSQL$SQLEXPRESS'
```

### Schritt 3: Firewall öffnen

```powershell
New-NetFirewallRule -DisplayName "IT-Desk SQL Server" -Direction Inbound -Protocol TCP -LocalPort 1433 `
  -RemoteAddress 10.0.0.0/24, 10.8.0.0/24 -Action Allow
```

Netze wie bei PostgreSQL anpassen.

## Fingerabdruck und Verbindungscode

IT-Desk erkennt den Server am **Fingerabdruck** seines Zertifikats. So musst du kein Zertifikat auf die Arbeitsplätze
verteilen. Beim ersten Verbinden zeigt IT-Desk den Fingerabdruck an. Du vergleichst ihn einmal mit dem Wert auf dem
Server und bestätigst.

Den Fingerabdruck auf dem Server ermitteln:

::: os
@@ PostgreSQL
```powershell
$c = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new("C:\Program Files\PostgreSQL\17\data\server.crt")
[BitConverter]::ToString([System.Security.Cryptography.SHA256]::Create().ComputeHash($c.RawData)) -replace '-'
```
@@ SQL Server
SQL Server zeigt sein Zertifikat im Fehlerprotokoll. Am einfachsten liest du den Fingerabdruck von einem Arbeitsplatz
aus, auf dem IT-Desk läuft: Beim ersten Verbinden zeigt IT-Desk ihn an. Prüfen kannst du ihn auf dem Server, wenn du ein
eigenes Zertifikat gewählt hast:

```powershell
Get-ChildItem Cert:\LocalMachine\My | ForEach-Object {
  "{0}  {1}" -f ([BitConverter]::ToString([System.Security.Cryptography.SHA256]::Create().ComputeHash($_.RawData)) -replace '-'), $_.Subject }
```
:::

Die Ausgabe ist eine Folge aus 64 Zeichen (0–9, A–F). IT-Desk zeigt sie in Vierergruppen; die Zeichen müssen
übereinstimmen.

Nach dem ersten Verbinden erzeugt IT-Desk den Verbindungscode selbst: Unter **Team → Benutzer & Rechte** bekommt jeder
neue Kollege eine **Einladung** mit Download-Link und Code. Damit verbindet er sich ohne Rückfrage.

## In IT-Desk einrichten

1. IT-Desk auf deinem Arbeitsplatz starten, **Datenquelle → Hinzufügen** und **Team-Server → Neue Team-Datenbank
   einrichten** wählen.
2. Datenbank (PostgreSQL oder SQL Server), Servername und Port eintragen. Verbindung: **Verschlüsselt, Zertifikat per Fingerabdruck (empfohlen)**.
3. Einrichtungskonto `postgres` bzw. `sa` mit dem Passwort aus der Installation.
4. IT-Desk zeigt den Fingerabdruck. Mit dem Wert vom Server vergleichen, dann **Stimmt überein – vertrauen** und noch
   einmal **Ja, vertrauen und verbinden**.
5. Deinen eigenen Benutzer anlegen. Du wirst der erste Administrator.

IT-Desk legt eigene Rollen an und braucht das Einrichtungskonto danach nur für Datenbank-Updates.

Weiter geht es in den [ersten Schritten, Teil B](Erste-Schritte.md#schritt-4-zweiten-administrator-anlegen-und-bestätigen).

## Sicherung unter Windows

Am einfachsten mit dem [Backup-Dienst](Backup-Dienst.md): Er läuft als Windows-Dienst, sichert nach Zeitplan auch auf
Freigaben und per SFTP und meldet Fehler dem ganzen Team. Ohne ihn geht es mit der Aufgabenplanung:

- PostgreSQL: Aufgabenplanung mit `pg_dump -Fc -f D:\Backup\itdesk.dump itdesk`.
- SQL Server Express hat keinen Agent: Aufgabenplanung mit
  `sqlcmd -S localhost\SQLEXPRESS -E -Q "BACKUP DATABASE [itdesk] TO DISK='D:\Backup\itdesk.bak' WITH INIT"`.

## Testen, ob alles stimmt

Vom Arbeitsplatz aus:

```powershell
Test-NetConnection db01.firma.local -Port 5432     # bzw. -Port 1433
```

`TcpTestSucceeded : True` heißt: erreichbar. Sonst Firewall-Regel und Netz prüfen.

Details: [PostgreSQL](../SERVER-SETUP.md) · [SQL Server](../SQLSERVER-SETUP.md)
