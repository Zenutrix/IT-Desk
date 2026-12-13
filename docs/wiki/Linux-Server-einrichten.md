# Linux-Server einrichten (Ubuntu / Debian)

Ein Skript richtet die Team-Datenbank für IT-Desk ein und sichert den Server gleich mit ab. Es fragt alles Schritt für
Schritt in Dialogfenstern ab. Du brauchst keine Linux-Kenntnisse, nur diese Anleitung. Dauer: etwa 10 Minuten.

## Was du brauchst

| Was | Hinweis |
|---|---|
| Einen Server oder eine VM | **Ubuntu 24.04 LTS**, **Ubuntu 26.04 LTS** oder **Debian 13**, frisch installiert. Ältere Versionen lehnt das Skript ab, weil sie bald keine Sicherheitsupdates mehr bekommen |
| Leistung | PostgreSQL: 1 CPU, 1 GB RAM, 10 GB Speicher reichen für viele Tausend Einträge. SQL Server: mindestens 2 GB RAM, nur x86_64 |
| Zugang | Ein Benutzer mit `sudo`-Rechten und SSH-Zugang |
| Netz | Der Server ist von den Arbeitsplätzen aus erreichbar (Büro, VPN oder Außenstelle) |

Welche Version läuft? Auf dem Server eingeben:

```bash
cat /etc/os-release
```

In der Zeile `PRETTY_NAME` muss Ubuntu 24.04, Ubuntu 26.04 oder Debian 13 stehen.

## Schritt 1: Mit dem Server verbinden

Öffne auf deinem Arbeitsplatz ein Terminal und melde dich per SSH am Server an.

::: os
@@ Windows
Startmenü → **Terminal** (oder **PowerShell**) öffnen und eingeben:

```powershell
ssh benutzer@db01.firma.local
```

Statt `benutzer` deinen Benutzernamen auf dem Server, statt `db01.firma.local` den Namen oder die IP-Adresse des Servers.
Beim ersten Mal fragt SSH, ob du dem Server vertraust: `yes` eintippen, Enter. Dann dein Passwort (es wird beim Tippen
nicht angezeigt, das ist normal).

Du kannst dafür natürlich auch IT-Desk selbst nehmen: einen SSH-Eintrag für den Server anlegen und doppelklicken.
@@ Linux
Terminal öffnen (meist Strg+Alt+T) und eingeben:

```bash
ssh benutzer@db01.firma.local
```

Statt `benutzer` deinen Benutzernamen auf dem Server, statt `db01.firma.local` den Namen oder die IP-Adresse des Servers.
Beim ersten Mal fragt SSH, ob du dem Server vertraust: `yes` eintippen, Enter. Dann dein Passwort (es wird beim Tippen
nicht angezeigt, das ist normal).
:::

Geklappt, wenn: die Eingabezeile jetzt etwa `benutzer@db01:~$` zeigt.

## Schritt 2: Skript herunterladen

Auf dem Server (also im SSH-Fenster) eingeben:

```bash
curl -fsSLO https://github.com/Zenutrix/IT-Desk/releases/download/channel-beta/itdesk-server-setup.sh
```

Das lädt immer die neueste Fassung von GitHub in den aktuellen Ordner. Was die Teile bedeuten:

| Teil | Bedeutung |
|---|---|
| `curl` | Programm zum Herunterladen |
| `-f` | bei einem Fehler abbrechen statt eine Fehlerseite zu speichern |
| `-sS` | keine Fortschrittsanzeige, Fehler aber zeigen |
| `-L` | Weiterleitungen folgen (GitHub leitet auf den eigentlichen Download um) |
| `-O` | unter dem Originalnamen `itdesk-server-setup.sh` speichern |

Fehlt `curl`? Dann zuerst `sudo apt install -y curl`.

Du willst erst lesen, was das Skript tut? `less itdesk-server-setup.sh` zeigt es an, `q` beendet die Anzeige.

## Schritt 3: Skript starten

```bash
sudo bash itdesk-server-setup.sh
```

`sudo` führt das Skript mit Administratorrechten aus und fragt dazu nach deinem Passwort. Jetzt öffnen sich nacheinander
die Dialoge. Bedienung: **Pfeiltasten** wählen, **Leertaste** markiert, **Tab** springt zu den Knöpfen, **Enter**
bestätigt, **Esc** bricht ab. Bis zur letzten Frage verändert das Skript nichts.

### Die Fragen im Einzelnen

1. **Datenbank:** Nimm **PostgreSQL**, wenn es keinen Grund dagegen gibt. SQL Server nur, wenn ihr ihn ohnehin betreibt.
2. **Von wo dürfen sich die Arbeitsplätze verbinden?**
   - **Nur aus diesem Netz:** Server und Arbeitsplätze stehen im selben Netz. Das Skript schlägt das Netz des Servers vor.
   - **Aus bestimmten Netzen:** Büro, VPN, Außenstellen. Mehrere Netze mit Komma trennen, zum Beispiel
     `10.0.0.0/24,10.8.0.0/24`. Das Netz deines VPN steht in der Konfiguration des VPN-Servers (bei WireGuard etwa die
     Zeile `Address`). Ein einzelner Rechner wird mit `/32` angegeben, zum Beispiel `203.0.113.7/32`.
   - **Von überall:** nur, wenn **vor** dem Server eine Firewall steht (Hardware-Firewall, Cloud-Security-Group, Router),
     die den Datenbank-Port nur für eure Netze öffnet. Das Skript fragt dann noch einmal nach.
3. **Adresse:** Unter diesem Namen oder dieser IP erreichen die Arbeitsplätze den Server. Wähl den Namen, den ihr auch
   sonst benutzt. Eine IP-Adresse funktioniert genauso.
4. **Port:** Den Standard (5432 bzw. 1433) übernehmen, außer eure Firewall verlangt einen anderen.
5. **Edition** (nur SQL Server): **Express** ist kostenlos und reicht für IT-Desk.
6. **Firewall einrichten?** Empfohlen: **Ja**. Nein nur, wenn ihr die Firewall dieses Servers selbst verwaltet.
7. **SSH absichern?** Empfohlen: **Ja**. Das Skript sperrt dich nicht aus: Die Passwort-Anmeldung bleibt an, solange
   noch kein SSH-Schlüssel hinterlegt ist.
8. **Zusammenfassung:** Alles prüfen, dann **Ja**. Die Einrichtung dauert ein paar Minuten.

## Schritt 4: Verbindungscode notieren

Am Ende zeigt das Skript den **Verbindungscode**, etwa so:

```text
itdesk://verbinden?typ=postgresql&host=db01.firma.local&port=5432&db=itdesk&fp=3F2A…
```

Der Code enthält Server, Port und den **Fingerabdruck** des Zertifikats. Damit erkennt IT-Desk genau diesen Server
wieder, ohne dass du Zertifikate auf die Arbeitsplätze verteilen musst. Der Code ist **kein Geheimnis**: Er enthält kein
Passwort. Er liegt auch in `/opt/itdesk-db/verbindungscode.txt`. Später wieder anzeigen:

```bash
sudo bash itdesk-server-setup.sh --code
```

Das Passwort des Einrichtungskontos (`postgres` bzw. `sa`) brauchst du gleich einmal in IT-Desk:

```bash
sudo cat /opt/itdesk-db/.env
```

Es steht hinter `POSTGRES_PASSWORD=` bzw. `MSSQL_SA_PASSWORD=`. Leg es in deinem Passwortmanager ab.

## Schritt 5: In IT-Desk verbinden

1. IT-Desk auf deinem Arbeitsplatz starten, **Datenquelle → Hinzufügen** und **Team-Server → Neue Team-Datenbank
   einrichten** wählen.
2. Den Verbindungscode in das Feld **Verbindungscode** einfügen. Server, Port und Datenbank füllt IT-Desk selbst aus.
3. Einrichtungskonto (`postgres` bzw. `sa`) und das Passwort aus Schritt 4 eingeben.
4. Deinen eigenen Benutzer anlegen. Du wirst der erste Administrator.

Kollegen lädst du danach über **Team → Benutzer & Rechte** ein. Beim Anlegen erstellt IT-Desk eine **Einladung** mit
Download-Link und Verbindungscode, die du per Klick kopierst. Das Startpasswort gibst du getrennt weiter.

Weiter geht es in den [ersten Schritten, Teil B](Erste-Schritte.md#schritt-4-zweiten-administrator-anlegen-und-bestätigen).

## Ohne Rückfragen (Automatisierung)

Für Ansible, Cloud-Init oder wiederholte Einrichtungen lassen sich alle Angaben übergeben:

```bash
# PostgreSQL, Zugriff aus Büro und VPN
sudo bash itdesk-server-setup.sh --db postgres --allow 10.0.0.0/24,10.8.0.0/24 --address db01.firma.local --yes

# SQL Server, Zugriff von überall (Firewall davor)
sudo bash itdesk-server-setup.sh --db mssql --allow any --address db01.firma.local --yes

# Nur anzeigen, was passieren würde
sudo bash itdesk-server-setup.sh --db postgres --allow 10.0.0.0/24 --dry-run
```

| Option | Bedeutung |
|---|---|
| `--db postgres` oder `--db mssql` | Datenbank |
| `--allow <Netze>` | Erlaubte Netze mit Komma, oder `any` für überall |
| `--address <Name/IP>` | Adresse im Verbindungscode (Standard: Rechnername) |
| `--port <Port>` | Standard 5432 bzw. 1433 |
| `--mssql-edition <Ed.>` | Express (Standard), Developer, Standard, Enterprise |
| `--skip-firewall` / `--skip-ssh` | Firewall bzw. SSH nicht anfassen |
| `--code` | Verbindungscode einer bestehenden Einrichtung anzeigen |
| `--yes` | Nicht nachfragen |
| `--dry-run` | Nichts ändern, nur anzeigen |
| `--help` | Hilfe |

## Was das Skript macht

| Bereich | Umsetzung |
|---|---|
| Datenbank | Offizielles Image (`postgres:17` bzw. `mcr.microsoft.com/mssql/server:2022-latest`), Daten im Docker-Volume, Neustart automatisch |
| Netzwerk | Container im Host-Netzwerk. Wichtig: Veröffentlichte Docker-Ports würden sonst die Firewall umgehen |
| Passwort | 32 Zeichen zufällig, nur in `/opt/itdesk-db/.env` (nur root lesbar), nie auf dem Bildschirm |
| TLS | Eigenes Zertifikat (RSA 3072, 10 Jahre). PostgreSQL nimmt von außen nur TLS-Verbindungen (`hostssl`) mit SCRAM-SHA-256 an, SQL Server erzwingt Verschlüsselung (`forceencryption`). IT-Desk prüft das Zertifikat über den Fingerabdruck im Verbindungscode |
| Firewall | ufw: eingehend alles zu; SSH mit Begrenzung gegen Durchprobieren; Datenbank-Port nur aus den erlaubten Netzen |
| SSH | Root nur mit Schlüssel; Passwort-Anmeldung wird nur abgeschaltet, wenn schon ein Schlüssel hinterlegt ist (kein Aussperren); fail2ban |
| Updates | unattended-upgrades für Sicherheitsupdates |
| Sicherung | `/usr/local/sbin/itdesk-backup` täglich um 02:15 nach `/var/backups/itdesk`, 14 Tage aufbewahrt |

Das Skript lässt sich gefahrlos erneut ausführen, etwa um ein weiteres Netz freizugeben: Passwort, Zertifikat und Daten
bleiben erhalten.

## Testen, ob alles stimmt

```bash
sudo ufw status verbose                # nur SSH und der Datenbank-Port aus den erlaubten Netzen
sudo docker ps                         # Container läuft, Status "healthy"
sudo /usr/local/sbin/itdesk-backup     # Sicherung von Hand, Ergebnis in /var/backups/itdesk
ls -lh /var/backups/itdesk             # Sicherungsdateien ansehen
```

Vom Arbeitsplatz aus prüfen, ob der Port erreichbar ist:

::: os
@@ Windows
```powershell
Test-NetConnection db01.firma.local -Port 5432
```

`TcpTestSucceeded : True` heißt: erreichbar.
@@ Linux
```bash
nc -zv db01.firma.local 5432
```

`succeeded` bzw. `open` heißt: erreichbar.
:::

## Eigene Zertifizierungsstelle (für Fortgeschrittene)

Hat deine Firma eine eigene Zertifizierungsstelle, kannst du deren Zertifikat verwenden: `server.crt` und `server.key`
nach `/opt/itdesk-db/tls` legen und das Skript erneut starten. In IT-Desk dann bei **Verbindung** „Verschlüsselt,
Zertifikat über eigene Zertifizierungsstelle“ wählen. Für alle anderen ist der Verbindungscode der einfachere und genauso sichere Weg.

## Wenn etwas nicht klappt

| Meldung | Lösung |
|---|---|
| „Unterstützt werden Ubuntu 24.04 LTS, Ubuntu 26.04 LTS und Debian 13“ | Betriebssystem aktualisieren oder neu installieren |
| „Bitte mit sudo ausführen“ | Befehl mit `sudo` davor wiederholen |
| `curl: (22) … 404` | Adresse genau abschreiben, am besten mit dem Kopieren-Knopf oben rechts am Befehl |
| IT-Desk erreicht den Server nicht | Ist das Netz des Arbeitsplatzes erlaubt? `sudo ufw status` zeigt die Regeln. Skript erneut starten und das Netz ergänzen |
| IT-Desk meldet „Zertifikat hat sich geändert“ | Wurde der Server neu aufgesetzt? Dann neuen Code mit `--code` holen. Sonst nicht verbinden und den Server prüfen lassen |
