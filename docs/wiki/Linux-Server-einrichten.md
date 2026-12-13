# Linux-Server einrichten (Debian / Ubuntu)

Das Skript [`tools/server-setup/itdesk-server-setup.sh`](../../tools/server-setup/itdesk-server-setup.sh) richtet die
Datenbank in Docker ein und sichert den Server gleich mit ab. Unterstützt: Debian 12/13, Ubuntu 22.04/24.04.

## Schnellstart

```bash
# Skript auf den Server kopieren, dann:
chmod +x itdesk-server-setup.sh

# PostgreSQL, Zugriff nur aus dem Firmennetz 10.0.0.0/24
sudo ./itdesk-server-setup.sh --db postgres --allow 10.0.0.0/24 --hostname db01.firma.local

# oder Microsoft SQL Server (Express, kostenlos bis 10 GB je Datenbank)
sudo ./itdesk-server-setup.sh --db mssql --allow 10.0.0.0/24 --hostname db01.firma.local
```

Erst ansehen, was passieren würde: `--dry-run`. Alle Optionen: `--help`.

Danach in IT-Desk: **Datenquelle → Hinzufügen → PostgreSQL bzw. SQL Server → Neue Team-Datenbank einrichten**.
Server, Port und Einrichtungskonto zeigt das Skript am Ende an. Das Passwort steht in `/opt/itdesk-db/.env`
(`sudo cat /opt/itdesk-db/.env`). Es wird nur für die Einrichtung und für spätere Datenbank-Updates gebraucht.

## Was das Skript macht

| Bereich | Umsetzung |
|---|---|
| Datenbank | Offizielles Image (`postgres:17` bzw. `mcr.microsoft.com/mssql/server:2022-latest`), Daten im Docker-Volume, Neustart automatisch |
| Netzwerk | Container im Host-Netzwerk. Wichtig: Veröffentlichte Docker-Ports umgehen sonst die Firewall |
| Passwort | 32 Zeichen zufällig, nur in `/opt/itdesk-db/.env` (nur root lesbar), nie auf dem Bildschirm |
| TLS | Selbstsigniertes Zertifikat (RSA 3072, 10 Jahre) für Hostnamen und IP-Adressen. PostgreSQL nimmt von außen nur TLS-Verbindungen (`hostssl`) mit SCRAM-SHA-256 an, SQL Server erzwingt Verschlüsselung (`forceencryption`) |
| Firewall | ufw: eingehend alles zu; SSH mit Begrenzung gegen Durchprobieren; Datenbank-Port nur aus den Netzen von `--allow` |
| SSH | Root nur mit Schlüssel; Passwort-Anmeldung wird nur abgeschaltet, wenn schon ein Schlüssel hinterlegt ist (kein Aussperren); fail2ban |
| Updates | unattended-upgrades für Sicherheitsupdates |
| Sicherung | `/usr/local/sbin/itdesk-backup` täglich um 02:15 nach `/var/backups/itdesk`, 14 Tage aufbewahrt |

Das Skript lässt sich gefahrlos erneut ausführen: Passwort, Zertifikat und Daten bleiben erhalten.

## TLS-Zertifikat auf den Clients

IT-Desk prüft das Zertifikat standardmäßig vollständig. Für das selbstsignierte Zertifikat gibt es zwei Wege:

1. **Empfohlen:** `/opt/itdesk-db/tls/server.crt` auf die Clients verteilen und als vertrauenswürdige Stammzertifizierungsstelle
   importieren (Windows: per GPO oder `certutil -addstore Root server.crt`). Dann bleibt „Vollständig prüfen“ eingestellt.
2. Ein Zertifikat deiner eigenen CA als `server.crt`/`server.key` nach `/opt/itdesk-db/tls` legen und das Skript erneut starten.

„Verschlüsselt, ohne Prüfung“ funktioniert auch, schützt aber nicht vor einem umgeleiteten Server.

## Testen, ob alles stimmt

```bash
sudo ufw status verbose                # nur SSH und der Datenbank-Port aus deinem Netz
sudo docker ps                          # Container läuft (healthy)
sudo /usr/local/sbin/itdesk-backup      # Sicherung von Hand, Ergebnis in /var/backups/itdesk
```

Von einem Client aus dem erlaubten Netz muss der Port erreichbar sein, von außerhalb nicht.
