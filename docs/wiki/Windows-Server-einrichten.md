# Windows-Server einrichten

Unter Windows gibt es kein Skript. Die Schritte sind kurz, weil beide Datenbanken einen grafischen Installer haben.

## PostgreSQL

1. Installer von postgresql.org (EDB) ausführen, Version 16 oder 17. Superuser-Passwort lang und zufällig wählen und im
   Passwortmanager ablegen.
2. TLS: Zertifikat und Schlüssel als `server.crt`/`server.key` in das Datenverzeichnis legen, in `postgresql.conf`
   `ssl = on` und `password_encryption = scram-sha-256` setzen.
3. `pg_hba.conf`: nur verschlüsselt und nur aus deinem Netz:
   ```
   hostssl all all 10.0.0.0/24 scram-sha-256
   ```
4. Windows-Firewall: eingehend TCP 5432 nur für dein Netz erlauben:
   ```powershell
   New-NetFirewallRule -DisplayName "IT-Desk PostgreSQL" -Direction Inbound -Protocol TCP -LocalPort 5432 -RemoteAddress 10.0.0.0/24 -Action Allow
   ```
5. Dienst neu starten, dann in IT-Desk **Datenquelle → Hinzufügen → PostgreSQL → Neue Team-Datenbank einrichten**.

Details: [SERVER-SETUP.md](../SERVER-SETUP.md)

## Microsoft SQL Server

1. SQL Server 2022 Express (oder vorhandene Instanz) installieren, Authentifizierung „Gemischter Modus“.
2. SQL Server-Konfigurations-Manager: TCP/IP aktivieren, festen Port 1433 setzen; unter „Protokolle“ ein Zertifikat
   wählen und **Verschlüsselung erzwingen** einschalten.
3. Windows-Firewall:
   ```powershell
   New-NetFirewallRule -DisplayName "IT-Desk SQL Server" -Direction Inbound -Protocol TCP -LocalPort 1433 -RemoteAddress 10.0.0.0/24 -Action Allow
   ```
4. In IT-Desk **Datenquelle → Hinzufügen → SQL Server → Neue Team-Datenbank einrichten**, mit `sa` oder einem Konto mit
   `sysadmin`. IT-Desk legt eigene Rollen an und braucht das Einrichtungskonto danach nur für Datenbank-Updates.

Details: [SQLSERVER-SETUP.md](../SQLSERVER-SETUP.md)

## Sicherung unter Windows

Am einfachsten mit dem [Backup-Dienst](Backup-Dienst.md): Er läuft als Windows-Dienst, sichert nach Zeitplan auch auf
Freigaben und per SFTP und meldet Fehler dem ganzen Team. Ohne ihn geht es mit der Aufgabenplanung:

- PostgreSQL: Aufgabenplanung mit `pg_dump -Fc -f D:\Backup\itdesk-%DATE%.dump itdesk`.
- SQL Server Express hat keinen Agent: Aufgabenplanung mit
  `sqlcmd -S localhost -E -Q "BACKUP DATABASE [itdesk] TO DISK='D:\Backup\itdesk.bak' WITH INIT"`.
  (`COMPRESSION` geht mit Express nicht und bringt bei verschlüsselten Inhalten ohnehin kaum etwas.)
