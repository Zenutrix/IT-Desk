#!/usr/bin/env bash
# IT-Desk Backup-Dienst als systemd-Dienst installieren (Debian/Ubuntu und andere Distributionen mit systemd).
# Anleitung: docs/wiki/Backup-Dienst.md
#
#   sudo ./install-linux.sh [Pfad/zu/itdesk-backup-service]
#
# Danach: Weboberfläche nur auf dem Server unter http://localhost:8765 – vom Arbeitsplatz per SSH-Tunnel:
#   ssh -L 8765:localhost:8765 benutzer@server     und im Browser http://localhost:8765
set -euo pipefail

src="${1:-$(dirname "$0")/itdesk-backup-service}"
die() { printf '\033[1;31mFehler:\033[0m %s\n' "$*" >&2; exit 1; }
[[ $EUID -eq 0 ]] || die "Bitte mit sudo ausführen."
[[ -f "$src" ]] || die "Programmdatei nicht gefunden: $src"
command -v systemctl >/dev/null || die "systemd fehlt."

install -m 0755 "$src" /usr/local/bin/itdesk-backup-service
install -d -m 0700 /etc/itdesk-backup

cat > /etc/systemd/system/itdesk-backup.service <<'EOF'
# Von install-linux.sh erzeugt.
[Unit]
Description=IT-Desk Backup-Dienst
After=network-online.target docker.service
Wants=network-online.target

[Service]
Type=notify
ExecStart=/usr/local/bin/itdesk-backup-service
Restart=on-failure
RestartSec=10
# Läuft als root: braucht Docker (Datenbank-Container) und darf /etc/itdesk-backup lesen.
# Sonst so eng wie möglich: kein Rechtegewinn, eigenes /tmp, Systemordner schreibgeschützt.
NoNewPrivileges=yes
PrivateTmp=yes
ProtectSystem=full
ReadWritePaths=/etc/itdesk-backup
ProtectKernelTunables=yes
ProtectKernelModules=yes
ProtectControlGroups=yes
RestrictSUIDSGID=yes

[Install]
WantedBy=multi-user.target
EOF

systemctl daemon-reload
systemctl enable --now itdesk-backup
for _ in $(seq 1 15); do [[ -s /etc/itdesk-backup/token ]] && break; sleep 1; done

cat <<EOF

IT-Desk Backup-Dienst läuft.
  Weboberfläche:     http://localhost:8765 (nur auf diesem Server)
  Vom Arbeitsplatz:  ssh -L 8765:localhost:8765 $(logname 2>/dev/null || echo benutzer)@$(hostname -f 2>/dev/null || hostname)
                     danach im Browser http://localhost:8765
  Anmelden:          sudo itdesk-backup-service --open   (Link, gilt 5 Minuten und nur einmal)
  Status:            systemctl status itdesk-backup     Protokoll: journalctl -u itdesk-backup
EOF
