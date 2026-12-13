# Sicherung und Notfall

## Was es gibt

| Art | Wer | Inhalt |
|---|---|---|
| Datenbanksicherung (`pg_dump`, `BACKUP DATABASE`) | Server-Betreiber | Alles, verschlüsselt wie in der Datenbank. Ohne IT-Desk-Konto unlesbar |
| [Backup-Dienst](Backup-Dienst.md) | Server-Betreiber, nach Zeitplan | Wie Datenbanksicherung, zusätzlich auf SFTP/FTP/Freigabe; Fehler sieht das ganze Team |
| **Datenquelle → Sicherung erstellen** | Administratoren, nur online | Eigene `.itdesk`-Datei mit eigenem Passwort; wird auf dem Server protokolliert und anderen Administratoren gemeldet |

## Zurückspielen

- PostgreSQL: `pg_restore -d itdesk --clean itdesk-JJJJ-MM-TT.dump`
- SQL Server: `RESTORE DATABASE [itdesk] FROM DISK = N'…\itdesk.bak' WITH REPLACE`

Mit dem Linux-Skript eingerichtet (Sicherungen unter `/var/backups/itdesk`):

```bash
# PostgreSQL
sudo docker exec -i itdesk-postgres sh -c 'PGPASSWORD="$POSTGRES_PASSWORD" pg_restore -U postgres -d itdesk --clean' \
  < /var/backups/itdesk/itdesk-JJJJ-MM-TT-HHMM.dump

# SQL Server
sudo docker cp /var/backups/itdesk/itdesk-JJJJ-MM-TT-HHMM.bak itdesk-mssql:/var/opt/mssql/data/restore.bak
sudo docker exec -u 0 itdesk-mssql chown 10001:0 /var/opt/mssql/data/restore.bak
# Kennwort über SQLCMDPASSWORD, nicht mit -P: Auf der Befehlszeile sähe es jeder in der Prozessliste.
# Anderer Port als 1433 (--port beim Einrichtungsskript)? Dann -S localhost,<port>.
sudo docker exec itdesk-mssql bash -c 'SQLCMDPASSWORD="$MSSQL_SA_PASSWORD" /opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa \
  -Q "RESTORE DATABASE [itdesk] FROM DISK = N'"'"'/var/opt/mssql/data/restore.bak'"'"' WITH REPLACE"'
```

Probier das Zurückspielen einmal aus, bevor du es im Ernstfall brauchst, z. B. in eine Datenbank `itdesk_probe`.
- `.itdesk`-Sicherung: in eine neue, leere Datenquelle über **Datenquelle → Sicherung einspielen**. Bricht das beim Team-Server
  ab, spiel dieselbe Sicherung am selben Rechner noch einmal ein, innerhalb von 7 Tagen. IT-Desk ergänzt dann nur, was fehlt.
  Was inzwischen geändert wurde, bleibt; was gelöscht wurde, kommt nicht zurück.

Nach dem Zurückspielen einer Datenbanksicherung gleichen die Clients beim nächsten Verbinden ab. Offline gemachte
Änderungen gehen nicht verloren: Bei Konflikten entsteht eine Kopie „… (Konflikt …)“.

## Laptop verloren oder Mitarbeiter ausgeschieden

1. Benutzer unter **Team → Benutzer & Rechte** entfernen. Seine lokale Kopie wird bei der nächsten Verbindung gelöscht.
2. IT-Desk wechselt dabei automatisch den Team-Schlüssel: Neue Daten sind für ihn unlesbar.
3. Ohne Verbindung hält das **Höchstalter der Offline-Kopie** (Team → Richtlinien): Danach löscht IT-Desk die Kopie beim Öffnen.
   Enthält sie noch nicht übertragene Änderungen, bleibt sie gesperrt liegen und wird beim nächsten Verbinden übertragen.
4. Zugangsdaten, die er kannte, an den Zielsystemen ändern. Das kann IT-Desk nicht für dich tun.

## Grenzen

- Ein unterbrochenes Einspielen lässt sich nur am selben Rechner fortsetzen, und nur 7 Tage lang. Der Vermerk liegt in den
  lokalen Einstellungen, nicht in der Datenquelle.
- Beim Fortsetzen bleibt inzwischen Geändertes einfach stehen. IT-Desk zeigt nicht an, worin es von der Sicherung abweicht.
- In eine lokale Datei wird immer alles oder nichts eingespielt. Dort gibt es nichts fortzusetzen.
- Bricht ein Bitwarden-Abgleich genau während eines Befehls ab, kann Bitwarden den Eintrag trotzdem gespeichert haben. Der
  nächste Abgleich erkennt das und verschiebt Doppelte in den Papierkorb.
- Sicherungen des Backup-Dienstes von Aufträgen, die vor dem Update des Dienstes gelöscht wurden, räumt niemand mehr auf.
  Lösch sie bei Bedarf von Hand.
