#!/usr/bin/env bash
# IT-Desk: Team-Datenbank auf Ubuntu oder Debian einrichten – PostgreSQL oder Microsoft SQL Server in Docker,
# samt Grundabsicherung des Servers. Anleitung: https://schoepf-tirol.at/Project/IT%20Desk/wiki/Linux-Server-einrichten.html
#
# Geführt (empfohlen): Das Skript fragt alles Schritt für Schritt ab.
#   sudo bash itdesk-server-setup.sh
#
# Ohne Rückfragen (Automatisierung):
#   sudo bash itdesk-server-setup.sh --db postgres --allow 10.0.0.0/24,10.8.0.0/24 --yes
#   sudo bash itdesk-server-setup.sh --db mssql --allow any --address db01.firma.local --yes
#
# Unterstützt: Ubuntu 24.04 LTS, Ubuntu 26.04 LTS, Debian 13.
#
# Was passiert:
#   1. Pakete: Docker (aus den Distributionspaketen), ufw, fail2ban, unattended-upgrades, openssl
#   2. Datenbank-Container mit Host-Netzwerk (so greift die Firewall wirklich – veröffentlichte Docker-Ports
#      würden ufw sonst umgehen), zufälligem Passwort in /opt/itdesk-db/.env (nur root lesbar), TLS-Zertifikat
#   3. Firewall: alles zu, nur SSH und der Datenbank-Port aus den erlaubten Netzen
#   4. SSH: kein Root-Login mit Passwort; Passwort-Anmeldung nur abschalten, wenn schon ein Schlüssel hinterlegt ist
#   5. Automatische Sicherheitsupdates und tägliche Datenbanksicherung nach /var/backups/itdesk (14 Tage)
#   6. Verbindungscode für IT-Desk: Server, Port und Fingerabdruck des Zertifikats. Damit vertraut IT-Desk genau
#      diesem Zertifikat – ohne Zertifizierungsstelle und ohne Zertifikat auf den Arbeitsplätzen.
#
# Das Skript ist wiederholbar: Vorhandenes Passwort, Zertifikat und Daten bleiben erhalten.
# Verbindungscode später erneut anzeigen:  sudo bash itdesk-server-setup.sh --code
set -euo pipefail

DB=""
ALLOW=""
ADDRESS=""
PORT=""
DIR="/opt/itdesk-db"
BACKUP_DIR="/var/backups/itdesk"
ASSUME_YES=0
DRY_RUN=0
SKIP_SSH=0
SKIP_FIREWALL=0
SHOW_CODE=0
MSSQL_EDITION="Express"
TITLE="IT-Desk – Datenbankserver einrichten"

usage() {
  cat <<'USAGE'
Aufruf:  sudo bash itdesk-server-setup.sh            (geführt, fragt alles ab)
         sudo bash itdesk-server-setup.sh --db postgres|mssql --allow <Netze>|any [Optionen] --yes

Optionen:
  --db postgres|mssql     Welche Datenbank (PostgreSQL wird empfohlen)
  --allow <Netze>         Netze, aus denen IT-Desk verbinden darf, mit Komma: z. B. 10.0.0.0/24,10.8.0.0/24
                          (Büro, VPN, Außenstellen). "any" = von überall, wenn eine Firewall vor dem Server
                          den Zugriff regelt.
  --address <Name/IP>     Adresse, unter der die Arbeitsplätze den Server erreichen (Standard: Rechnername)
  --port <Port>           Datenbank-Port (Standard: 5432 bzw. 1433)
  --mssql-edition <Ed.>   Express (Standard), Developer, Standard, Enterprise (Lizenz beachten)
  --skip-ssh              SSH-Konfiguration nicht anfassen
  --skip-firewall         Firewall (ufw) nicht anfassen
  --code                  Nur den Verbindungscode einer bestehenden Einrichtung anzeigen
  --yes                   Nicht nachfragen
  --dry-run               Nur anzeigen, was passieren würde
  -h, --help              Diese Hilfe
USAGE
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --db) DB="${2:-}"; shift 2 ;;
    --allow) ALLOW="${2:-}"; shift 2 ;;
    --address|--hostname) ADDRESS="${2:-}"; shift 2 ;;
    --port) PORT="${2:-}"; shift 2 ;;
    --mssql-edition) MSSQL_EDITION="${2:-}"; shift 2 ;;
    --skip-ssh) SKIP_SSH=1; shift ;;
    --skip-firewall) SKIP_FIREWALL=1; shift ;;
    --code) SHOW_CODE=1; shift ;;
    --yes) ASSUME_YES=1; shift ;;
    --dry-run) DRY_RUN=1; shift ;;
    -h|--help) usage; exit 0 ;;
    *) echo "Unbekannte Option: $1" >&2; usage; exit 2 ;;
  esac
done

say()  { printf '\033[1;34m==>\033[0m %s\n' "$*"; }
warn() { printf '\033[1;33m!!\033[0m  %s\n' "$*" >&2; }
die()  { printf '\033[1;31mFehler:\033[0m %s\n' "$*" >&2; exit 1; }
run()  { if [[ $DRY_RUN -eq 1 ]]; then printf '    [dry-run] %s\n' "$*"; else "$@"; fi; }

# ---- Verbindungscode -------------------------------------------------------------------------
# Format wie in IT-Desk (ConnectionCode): itdesk://verbinden?typ=…&host=…&port=…&db=itdesk&fp=<SHA-256>
cert_fingerprint() { openssl x509 -in "$DIR/tls/server.crt" -noout -fingerprint -sha256 | cut -d= -f2 | tr -d ':'; }
group4() { sed 's/.\{4\}/& /g; s/ $//' <<< "$1"; }
connection_code() {
  local typ="postgresql"; [[ "$1" == "mssql" ]] && typ="sqlserver"
  printf 'itdesk://verbinden?typ=%s&host=%s&port=%s&db=itdesk&fp=%s' "$typ" "$2" "$3" "$4"
}

if [[ $SHOW_CODE -eq 1 ]]; then
  [[ $EUID -eq 0 ]] || die "Bitte mit sudo ausführen."
  [[ -r "$DIR/verbindungscode.txt" ]] || die "Noch keine Einrichtung gefunden ($DIR/verbindungscode.txt fehlt)."
  cat "$DIR/verbindungscode.txt"
  exit 0
fi

# ---- System prüfen -------------------------------------------------------------------------------
[[ $DRY_RUN -eq 1 || $EUID -eq 0 ]] || die "Bitte mit sudo ausführen:  sudo bash $0"
[[ -r /etc/os-release ]] || die "/etc/os-release fehlt – unterstützt werden Ubuntu 24.04, Ubuntu 26.04 und Debian 13."
# shellcheck disable=SC1091
. /etc/os-release
case "${ID:-}:${VERSION_ID:-}" in
  ubuntu:24.04|ubuntu:26.04|debian:13) ;;
  *) die "Unterstützt werden Ubuntu 24.04 LTS, Ubuntu 26.04 LTS und Debian 13 (gefunden: ${PRETTY_NAME:-unbekannt}).
       Ältere Versionen bekommen bald keine Sicherheitsupdates mehr. Bitte zuerst das Betriebssystem aktualisieren." ;;
esac

# ---- Geführte Abfrage ------------------------------------------------------------------------------
INTERACTIVE=0
if [[ -z "$DB" && $ASSUME_YES -eq 0 ]]; then
  [[ -t 0 && -t 1 ]] || die "Für die geführte Einrichtung ein Terminal öffnen – oder alle Angaben als Optionen übergeben (--help)."
  INTERACTIVE=1
  if ! command -v whiptail >/dev/null 2>&1; then
    say "Dialogprogramm (whiptail) installieren"
    apt-get update -q && DEBIAN_FRONTEND=noninteractive apt-get install -y -q whiptail
  fi
fi

# Dialoge. Abbrechen (Esc) beendet das Skript, bevor etwas verändert wurde.
ask_menu()  { whiptail --title "$TITLE" --menu "$1" 22 78 "$2" "${@:3}" 3>&1 1>&2 2>&3 || die "Abgebrochen. Es wurde nichts verändert."; }
ask_input() { whiptail --title "$TITLE" --inputbox "$1" 20 78 "$2" 3>&1 1>&2 2>&3 || die "Abgebrochen. Es wurde nichts verändert."; }
ask_yesno() { whiptail --title "$TITLE" --yes-button "Ja" --no-button "Nein" --yesno "$1" 20 78; }
show_msg()  { whiptail --title "$TITLE" --ok-button "Weiter" --msgbox "$1" 24 78; }

# Netz des Standard-Netzwerkadapters, z. B. 10.0.0.0/24 (Vorschlag für die erlaubten Netze).
local_net() {
  local dev; dev=$(ip route show default 2>/dev/null | awk '{print $5; exit}')
  [[ -n "$dev" ]] && ip -o -4 route show dev "$dev" scope link 2>/dev/null | awk '{print $1; exit}'
}

if [[ $INTERACTIVE -eq 1 ]]; then
  show_msg "Willkommen!

Dieses Skript richtet auf diesem Server die Datenbank für IT-Desk ein und sichert den Server gleich mit ab:

  • Datenbank in Docker (PostgreSQL oder SQL Server)
  • verschlüsselte Verbindungen (TLS) mit eigenem Zertifikat
  • Firewall, SSH-Absicherung, automatische Sicherheitsupdates
  • tägliche Sicherung der Datenbank

Am Ende bekommst du einen Verbindungscode. Den fügst du in IT-Desk ein – fertig.

Bis zur letzten Frage wird nichts verändert. Mit Esc brichst du ab."

  DB=$(ask_menu "Welche Datenbank soll IT-Desk verwenden?

Nimm PostgreSQL, wenn es keinen Grund dagegen gibt. SQL Server nur, wenn ihr ihn ohnehin betreibt." 2 \
    postgres "PostgreSQL 17 (empfohlen, kostenlos)" \
    mssql "Microsoft SQL Server 2022 (Express kostenlos)")

  net=$(local_net || true)
  access=$(ask_menu "Von wo dürfen sich die Arbeitsplätze mit der Datenbank verbinden?

Die Datenbank ist zusätzlich durch Passwort und Verschlüsselung geschützt. Je enger der Zugang, desto besser." 3 \
    local "Nur aus diesem Netz${net:+ ($net)}" \
    list "Aus bestimmten Netzen (Büro, VPN, Außenstellen)" \
    any "Von überall – eine Firewall vor dem Server regelt das")
  case "$access" in
    local) [[ -n "$net" ]] || die "Das Netz dieses Servers ließ sich nicht ermitteln. Starte erneut und wähl „bestimmte Netze“."
           ALLOW="$net" ;;
    list)  ALLOW=$(ask_input "Erlaubte Netze, mit Komma getrennt.

Beispiele:
  10.0.0.0/24        Büro
  10.8.0.0/24        VPN (WireGuard, OpenVPN …)
  192.168.50.0/24    Außenstelle
  203.0.113.7/32     ein einzelner Rechner

Das VPN-Netz steht in der Konfiguration deines VPN-Servers." "${net:-10.0.0.0/24}") ;;
    any)   ALLOW="any"
           ask_yesno "Von überall erreichbar – bitte bestätigen:

Das ist nur richtig, wenn VOR diesem Server eine Firewall steht (Hardware-Firewall, Cloud-Security-Group, Router), die den Datenbank-Port nur für eure Netze öffnet.

Steht der Server direkt im Internet, wähl stattdessen „bestimmte Netze“.

Steht eine Firewall davor?" || die "Abgebrochen. Starte das Skript erneut und wähl die erlaubten Netze." ;;
  esac

  # Adresse für den Verbindungscode: Name oder IP, unter der die Arbeitsplätze den Server erreichen.
  fqdn=$(hostname -f 2>/dev/null || hostname)
  addr_items=("$fqdn" "Rechnername")
  for ip in $(hostname -I 2>/dev/null); do [[ "$ip" == *:* ]] || addr_items+=("$ip" "IP-Adresse"); done
  addr_items+=("andere" "eigene Eingabe (z. B. DNS-Name im VPN)")
  ADDRESS=$(ask_menu "Unter welcher Adresse erreichen die Arbeitsplätze diesen Server?

Sie steht im Verbindungscode. Das Zertifikat prüft IT-Desk über seinen Fingerabdruck – eine IP-Adresse funktioniert also genauso gut wie ein Name." $(( ${#addr_items[@]} / 2 )) "${addr_items[@]}")
  [[ "$ADDRESS" == "andere" ]] && ADDRESS=$(ask_input "Adresse des Servers (DNS-Name oder IP):" "$fqdn")

  default_port=5432; [[ "$DB" == "mssql" ]] && default_port=1433
  PORT=$(ask_input "Port der Datenbank.

Den Standard ($default_port) nur ändern, wenn er schon belegt ist oder eure Firewall es verlangt." "$default_port")

  if [[ "$DB" == "mssql" ]]; then
    MSSQL_EDITION=$(ask_menu "Welche SQL-Server-Edition?

Express ist kostenlos (bis 10 GB pro Datenbank – für IT-Desk mehr als genug). Standard und Enterprise brauchen eine Lizenz." 3 \
      Express "kostenlos (empfohlen)" Standard "mit Lizenz" Enterprise "mit Lizenz")
  fi

  ask_yesno "Firewall auf diesem Server (ufw) einrichten?

Empfohlen: alles zu, nur SSH und der Datenbank-Port aus den erlaubten Netzen.
Wähl „Nein“, wenn ihr die Firewall dieses Servers selbst verwaltet." || SKIP_FIREWALL=1
  ask_yesno "SSH absichern?

  • kein Root-Login mit Passwort
  • Passwort-Anmeldung aus, sobald ein SSH-Schlüssel hinterlegt ist
  • fail2ban sperrt Angreifer nach 5 Fehlversuchen

Empfohlen. Wähl „Nein“, wenn SSH bei euch zentral verwaltet wird." || SKIP_SSH=1
fi

# ---- Eingaben prüfen ---------------------------------------------------------------------------
[[ "$DB" == "postgres" || "$DB" == "mssql" ]] || { usage; die "--db postgres oder --db mssql angeben."; }
[[ -n "$ALLOW" ]] || { usage; die "--allow fehlt (Netze mit Komma oder \"any\")."; }
if [[ "$ALLOW" == "any" ]]; then
  ALLOW_LIST=("0.0.0.0/0" "::/0")
else
  IFS=',' read -r -a ALLOW_LIST <<< "${ALLOW// /}"
  for net in "${ALLOW_LIST[@]}"; do
    [[ "$net" =~ ^[0-9]{1,3}(\.[0-9]{1,3}){3}(/[0-9]{1,2})?$ || "$net" =~ ^[0-9a-fA-F:]+(/[0-9]{1,3})?$ ]] \
      || die "Ungültiges Netz: $net (Beispiel: 10.0.0.0/24)"
  done
fi
[[ -n "$ADDRESS" ]] || ADDRESS="$(hostname -f 2>/dev/null || hostname)"
[[ "$ADDRESS" =~ ^[A-Za-z0-9.:-]+$ ]] || die "Ungültige Adresse: $ADDRESS"
[[ "$MSSQL_EDITION" =~ ^(Express|Developer|Standard|Enterprise|EnterpriseCore)$ ]] || die "Unbekannte Edition: $MSSQL_EDITION"
if [[ -z "$PORT" ]]; then [[ "$DB" == "postgres" ]] && PORT=5432 || PORT=1433; fi
[[ "$PORT" =~ ^[0-9]+$ && "$PORT" -ge 1 && "$PORT" -le 65535 ]] || die "Ungültiger Port: $PORT"

if [[ "$DB" == "mssql" ]]; then
  [[ "$(uname -m)" == "x86_64" ]] || die "SQL Server für Linux gibt es nur für x86_64 (gefunden: $(uname -m))."
  mem_kb=$(awk '/MemTotal/ {print $2}' /proc/meminfo)
  (( mem_kb >= 2000000 )) || die "SQL Server braucht mindestens 2 GB Arbeitsspeicher."
fi

allow_text="${ALLOW_LIST[*]}"; [[ "$ALLOW" == "any" ]] && allow_text="überall (Firewall davor)"
if [[ "$DB" == "postgres" ]]; then db_text="PostgreSQL 17"; else db_text="SQL Server 2022 ($MSSQL_EDITION)"; fi
summary="Datenbank:     $db_text
Adresse:       $ADDRESS, Port $PORT
Erlaubt aus:   $allow_text
Firewall:      $([[ $SKIP_FIREWALL -eq 1 ]] && echo "nicht anfassen" || echo "einrichten (ufw)")
SSH:           $([[ $SKIP_SSH -eq 1 ]] && echo "nicht anfassen" || echo "absichern")
Sicherung:     täglich 02:15 nach $BACKUP_DIR (14 Tage)"

if [[ $INTERACTIVE -eq 1 ]]; then
  ask_yesno "Alles bereit. So wird eingerichtet:

$summary

Jetzt einrichten? Das dauert ein paar Minuten." || die "Abgebrochen. Es wurde nichts verändert."
elif [[ $ASSUME_YES -eq 0 && $DRY_RUN -eq 0 ]]; then
  printf '%s\n' "$summary"
  read -r -p "Fortfahren? [j/N] " answer
  [[ "$answer" =~ ^[jJyY]$ ]] || die "Abgebrochen."
fi
# Name im Zertifikat (für Clients mit eigener Prüfung über eine Zertifizierungsstelle).
HOSTNAME_TLS="$ADDRESS"
# Bei einer IP-Adresse den Rechnernamen ins Zertifikat schreiben (die IPs stehen ohnehin darin).
[[ "$HOSTNAME_TLS" =~ ^[0-9.]+$ || "$HOSTNAME_TLS" == *:* ]] && HOSTNAME_TLS="$(hostname -f 2>/dev/null || hostname)"

# ---- 1. Pakete -----------------------------------------------------------------------------
say "Pakete installieren"
export DEBIAN_FRONTEND=noninteractive
run apt-get update -q
compose_pkg="docker-compose-v2"
if ! apt-cache show docker-compose-v2 >/dev/null 2>&1; then compose_pkg="docker-compose"; fi
if ! command -v docker >/dev/null 2>&1; then
  run apt-get install -y -q docker.io "$compose_pkg"
fi
run apt-get install -y -q ufw fail2ban unattended-upgrades openssl ca-certificates
run systemctl enable --now docker
compose() { if docker compose version >/dev/null 2>&1; then docker compose "$@"; else docker-compose "$@"; fi; }

# ---- 2. Verzeichnis, Passwort, Zertifikat ----------------------------------------------------
say "Verzeichnis $DIR vorbereiten"
run install -d -m 0750 "$DIR" "$DIR/tls"
run install -d -m 0700 "$BACKUP_DIR"

if [[ $DRY_RUN -eq 0 && ! -s "$DIR/.env" ]]; then
  # Zufallspasswort mit Groß-/Kleinbuchstaben, Ziffern und Sonderzeichen (SQL Server verlangt drei Klassen).
  pw="$(openssl rand -base64 48 | tr -dc 'A-Za-z0-9' | cut -c1-28)Aa1!"
  umask 077
  printf 'DB_PASSWORD=%s\n' "$pw" > "$DIR/.env"
  unset pw
fi
run chmod 600 "$DIR/.env"

if [[ $DRY_RUN -eq 0 && ! -s "$DIR/tls/server.crt" ]]; then
  say "Selbstsigniertes TLS-Zertifikat erzeugen (10 Jahre, $HOSTNAME_TLS)"
  san="DNS:$HOSTNAME_TLS,DNS:localhost,IP:127.0.0.1"
  for ip in $(hostname -I 2>/dev/null); do san="$san,IP:$ip"; done
  openssl req -x509 -newkey rsa:3072 -sha256 -days 3650 -nodes \
    -subj "/CN=$HOSTNAME_TLS" -addext "subjectAltName=$san" \
    -keyout "$DIR/tls/server.key" -out "$DIR/tls/server.crt" 2>/dev/null
fi
# Container-Benutzer: postgres = 999, mssql = 10001. Schlüssel nur für sie lesbar.
if [[ "$DB" == "postgres" ]]; then uid=999; else uid=10001; fi
# Das Verzeichnis selbst muss der Container-Benutzer betreten dürfen (Gruppe), sonst startet die Datenbank nicht.
run chown "root:$uid" "$DIR/tls"
run chmod 0750 "$DIR/tls"
run chown "$uid:$uid" "$DIR/tls/server.key" "$DIR/tls/server.crt"
run chmod 600 "$DIR/tls/server.key"
run chmod 644 "$DIR/tls/server.crt"

# ---- Compose-Datei ---------------------------------------------------------------------------
say "Container-Konfiguration schreiben"
if [[ "$DB" == "postgres" ]]; then
  hba_lines=""
  for net in "${ALLOW_LIST[@]}"; do hba_lines+="hostssl all all $net scram-sha-256"$'\n'; done
  compose_file=$(cat <<EOF
# Von itdesk-server-setup.sh erzeugt. Host-Netzwerk, damit die Firewall (ufw) den Port wirklich schützt.
services:
  postgres:
    image: postgres:17
    container_name: itdesk-postgres
    restart: unless-stopped
    network_mode: host
    environment:
      POSTGRES_PASSWORD: \${DB_PASSWORD}
      POSTGRES_INITDB_ARGS: "--auth-host=scram-sha-256 --auth-local=scram-sha-256"
    command:
      - postgres
      - -c
      - port=$PORT
      - -c
      - listen_addresses=*
      - -c
      - ssl=on
      - -c
      - ssl_cert_file=/tls/server.crt
      - -c
      - ssl_key_file=/tls/server.key
      - -c
      - ssl_min_protocol_version=TLSv1.2
      - -c
      - password_encryption=scram-sha-256
      - -c
      - hba_file=/etc/itdesk/pg_hba.conf
      - -c
      - log_connections=on
      - -c
      - log_disconnections=on
    volumes:
      - pgdata:/var/lib/postgresql/data
      - ./tls:/tls:ro
      - ./pg_hba.conf:/etc/itdesk/pg_hba.conf:ro
    healthcheck:
      test: ["CMD-SHELL", "pg_isready -p $PORT -U postgres"]
      interval: 10s
      retries: 6
volumes:
  pgdata:
EOF
)
  if [[ $DRY_RUN -eq 0 ]]; then
    printf '%s\n' "$compose_file" > "$DIR/docker-compose.yml"
    cat > "$DIR/pg_hba.conf" <<EOF
# Von itdesk-server-setup.sh erzeugt: lokal per Passwort, von außen nur verschlüsselt (TLS) und nur aus dem erlaubten Netz.
local   all all                scram-sha-256
hostssl all all 127.0.0.1/32   scram-sha-256
hostssl all all ::1/128        scram-sha-256
${hba_lines}
EOF
    chmod 644 "$DIR/pg_hba.conf"
  fi
else
  compose_file=$(cat <<EOF
# Von itdesk-server-setup.sh erzeugt. Host-Netzwerk, damit die Firewall (ufw) den Port wirklich schützt.
services:
  mssql:
    image: mcr.microsoft.com/mssql/server:2022-latest
    container_name: itdesk-mssql
    restart: unless-stopped
    network_mode: host
    environment:
      ACCEPT_EULA: "Y"
      MSSQL_PID: "$MSSQL_EDITION"
      MSSQL_SA_PASSWORD: \${DB_PASSWORD}
      MSSQL_TCP_PORT: "$PORT"
    volumes:
      - mssqldata:/var/opt/mssql
      - ./tls:/tls:ro
volumes:
  mssqldata:
EOF
)
  if [[ $DRY_RUN -eq 0 ]]; then
    printf '%s\n' "$compose_file" > "$DIR/docker-compose.yml"
    cat > "$DIR/mssql.conf" <<EOF
[network]
tlscert = /tls/server.crt
tlskey = /tls/server.key
tlsprotocols = 1.2
forceencryption = 1
tcpport = $PORT
EOF
    chmod 644 "$DIR/mssql.conf"
  fi
fi

say "Container starten"
if [[ $DRY_RUN -eq 0 ]]; then (cd "$DIR" && compose pull -q && compose up -d); else echo "    [dry-run] docker compose up -d in $DIR"; fi

if [[ "$DB" == "mssql" && $DRY_RUN -eq 0 ]]; then
  # SQL Server schreibt mssql.conf beim Start selbst: nicht schreibgeschützt einbinden, sondern ins Datenvolume kopieren.
  say "TLS für SQL Server erzwingen"
  for _ in $(seq 1 30); do docker exec itdesk-mssql test -d /var/opt/mssql 2>/dev/null && break; sleep 2; done
  docker cp "$DIR/mssql.conf" itdesk-mssql:/var/opt/mssql/mssql.conf
  docker exec -u 0 itdesk-mssql chown 10001:0 /var/opt/mssql/mssql.conf
  docker restart itdesk-mssql >/dev/null
fi

# ---- 3. Firewall -------------------------------------------------------------------------------
if [[ $SKIP_FIREWALL -eq 0 ]]; then
  say "Firewall (ufw): alles zu, nur SSH und Datenbank aus: $allow_text"
  # Ohne vorzeitiges exit in awk: sonst SIGPIPE für sshd, und pipefail bricht das Skript ab.
  ssh_port=$(sshd -T 2>/dev/null | awk '/^port / && !p {p=$2} END {print p}' || true)
  ssh_port=${ssh_port:-22}
  run ufw default deny incoming
  run ufw default allow outgoing
  run ufw limit "$ssh_port/tcp" comment 'SSH'
  # Eigene Freigaben aus einem früheren Lauf entfernen: ein engeres --allow soll wirklich enger werden.
  for n in $(ufw status numbered 2>/dev/null | awk -F'[][]' '/IT-Desk Datenbank/ {gsub(/ /,"",$2); print $2}' | sort -rn); do
    run ufw --force delete "$n" >/dev/null
  done
  if [[ "$ALLOW" == "any" ]]; then
    run ufw allow "$PORT/tcp" comment 'IT-Desk Datenbank'
  else
    for net in "${ALLOW_LIST[@]}"; do
      run ufw allow from "$net" to any port "$PORT" proto tcp comment 'IT-Desk Datenbank'
    done
  fi
  run ufw --force enable
fi

# ---- 4. SSH ------------------------------------------------------------------------------------
if [[ $SKIP_SSH -eq 0 && -d /etc/ssh/sshd_config.d ]]; then
  say "SSH absichern"
  has_key=0
  for f in /root/.ssh/authorized_keys /home/*/.ssh/authorized_keys; do
    [[ -s "$f" ]] && has_key=1
  done
  conf="/etc/ssh/sshd_config.d/50-itdesk-hardening.conf"
  {
    echo "# Von itdesk-server-setup.sh erzeugt"
    echo "PermitRootLogin prohibit-password"
    echo "MaxAuthTries 4"
    echo "X11Forwarding no"
    if [[ $has_key -eq 1 ]]; then echo "PasswordAuthentication no"; fi
  } > /tmp/itdesk-sshd.conf
  if [[ $DRY_RUN -eq 0 ]]; then
    install -m 0644 /tmp/itdesk-sshd.conf "$conf"
    if sshd -t; then systemctl reload ssh 2>/dev/null || systemctl reload sshd; else rm -f "$conf"; warn "SSH-Konfiguration ungültig – nicht übernommen."; fi
  fi
  rm -f /tmp/itdesk-sshd.conf
  [[ $has_key -eq 1 ]] || warn "Kein SSH-Schlüssel hinterlegt: Passwort-Anmeldung bleibt an. Hinterleg einen Schlüssel und starte das Skript erneut."
  cat > /tmp/itdesk-jail.conf <<'EOF'
[sshd]
enabled = true
backend = systemd
maxretry = 5
bantime = 1h
EOF
  run install -m 0644 /tmp/itdesk-jail.conf /etc/fail2ban/jail.d/itdesk.conf
  rm -f /tmp/itdesk-jail.conf
  run systemctl enable --now fail2ban
  run systemctl restart fail2ban
fi

# ---- 5. Updates und Sicherung --------------------------------------------------------------------
say "Automatische Sicherheitsupdates einschalten"
if [[ $DRY_RUN -eq 0 ]]; then
  printf 'APT::Periodic::Update-Package-Lists "1";\nAPT::Periodic::Unattended-Upgrade "1";\n' > /etc/apt/apt.conf.d/20auto-upgrades
fi

say "Tägliche Sicherung nach $BACKUP_DIR (14 Tage)"
# Eigenes Skript statt langer Crontab-Zeile: kein Passwort in der Crontab, kein Quoting-Ärger.
# Platzhalter @PORT@ und @BACKUP_DIR@ werden unten ersetzt; das Passwort liest der Container aus seiner eigenen Umgebung.
if [[ "$DB" == "postgres" ]]; then
  read -r -d '' backup_script <<'EOF' || true
#!/usr/bin/env bash
# Von itdesk-server-setup.sh erzeugt: Sicherung der IT-Desk-Datenbank (Inhalte sind Ende-zu-Ende verschlüsselt).
# Aufruf: itdesk-backup [Datenbankname]   (Standard: itdesk)
set -euo pipefail
umask 077
db="${1:-itdesk}"
[[ "$db" =~ ^[A-Za-z0-9_]+$ ]] || { echo "Ungültiger Datenbankname" >&2; exit 2; }
out="@BACKUP_DIR@/itdesk-$(date +%F-%H%M).dump"
# Erst in eine Teildatei schreiben: Eine abgebrochene Sicherung darf nie wie eine fertige aussehen.
trap 'rm -f "$out.part"' EXIT
docker exec itdesk-postgres sh -c 'PGPASSWORD="$POSTGRES_PASSWORD" exec pg_dump -U postgres -p @PORT@ -Fc "$1"' sh "$db" > "$out.part"
mv "$out.part" "$out"
find "@BACKUP_DIR@" -type f -name 'itdesk-*' -mtime +14 -delete
EOF
else
  read -r -d '' backup_script <<'EOF' || true
#!/usr/bin/env bash
# Von itdesk-server-setup.sh erzeugt: Sicherung der IT-Desk-Datenbank (Inhalte sind Ende-zu-Ende verschlüsselt).
# Aufruf: itdesk-backup [Datenbankname]   (Standard: itdesk)
set -euo pipefail
umask 077
db="${1:-itdesk}"
[[ "$db" =~ ^[A-Za-z0-9_]+$ ]] || { echo "Ungültiger Datenbankname" >&2; exit 2; }
out="@BACKUP_DIR@/itdesk-$(date +%F-%H%M).bak"
docker exec -e DB_NAME="$db" itdesk-mssql bash -c 'SQLCMDPASSWORD="$MSSQL_SA_PASSWORD" /opt/mssql-tools18/bin/sqlcmd -C -b -S localhost,@PORT@ -U sa -Q "BACKUP DATABASE [$DB_NAME] TO DISK = N'"'"'/var/opt/mssql/data/itdesk-backup.bak'"'"' WITH INIT"'
trap 'rm -f "$out.part"' EXIT
docker cp itdesk-mssql:/var/opt/mssql/data/itdesk-backup.bak "$out.part"
mv "$out.part" "$out"
find "@BACKUP_DIR@" -type f -name 'itdesk-*' -mtime +14 -delete
EOF
fi
if [[ $DRY_RUN -eq 0 ]]; then
  backup_script=${backup_script//@PORT@/$PORT}
  backup_script=${backup_script//@BACKUP_DIR@/$BACKUP_DIR}
  printf '%s\n' "$backup_script" > /usr/local/sbin/itdesk-backup
  chmod 750 /usr/local/sbin/itdesk-backup
  printf '# Von itdesk-server-setup.sh erzeugt: tägliche Sicherung der IT-Desk-Datenbank.\n15 2 * * * root /usr/local/sbin/itdesk-backup\n' > /etc/cron.d/itdesk-backup
  chmod 644 /etc/cron.d/itdesk-backup
fi

# ---- 6. Verbindungscode --------------------------------------------------------------------------
if [[ "$DB" == "postgres" ]]; then login="postgres"; else login="sa"; fi
fp=""; code=""
if [[ $DRY_RUN -eq 0 && -s "$DIR/tls/server.crt" ]]; then
  fp=$(cert_fingerprint)
  code=$(connection_code "$DB" "$ADDRESS" "$PORT" "$fp")
  umask 077
  printf 'Verbindungscode für IT-Desk (kein Geheimnis – enthält kein Passwort):\n\n%s\n\nFingerabdruck des Zertifikats (zum Vergleichen):\n%s\n' \
    "$code" "$(group4 "$fp")" > "$DIR/verbindungscode.txt"
  chmod 600 "$DIR/verbindungscode.txt"
fi

result="Fertig! Die Datenbank läuft.

So geht es weiter (auf deinem Arbeitsplatz):
 1. IT-Desk starten: Datenquelle → Hinzufügen → Team-Server
 2. „Server einrichten …“ wählen und den Verbindungscode einfügen
 3. Einrichtungskonto: $login
    Passwort anzeigen:  sudo cat $DIR/.env
    (nur für die Einrichtung, danach meldet sich niemand mehr damit an)

Verbindungscode (auch in $DIR/verbindungscode.txt):
${code:-(Testlauf – kein Code)}

Fingerabdruck:
$(group4 "${fp:-–}")"

if [[ $INTERACTIVE -eq 1 ]]; then show_msg "$result"; fi
cat <<SUMMARY

============================================================================================
$result

Firewall prüfen:   sudo ufw status verbose
Code erneut:       sudo bash $0 --code
Sicherungen:       $BACKUP_DIR, täglich 02:15, 14 Tage
Tipp: Für Sicherungen auf ein NAS oder einen zweiten Server den IT-Desk-Backup-Dienst einrichten
      (Wiki: Backup-Dienst).
============================================================================================
SUMMARY
