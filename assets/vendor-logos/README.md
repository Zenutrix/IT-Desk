# Herstellerlogos

Original-Logos der unterstützten Datenbankserver und Herstellersymbole der Sitzungstypen. In der App als Vektor in `src/ITDesk.App/Controls/VendorLogos.axaml` übertragen (SQL Server nur das Symbol, ohne Schriftzug).

| Datei | Quelle | Rechte |
|---|---|---|
| `PostgreSQL_logo.3colors.svg` | https://wiki.postgresql.org/wiki/Logo | Marke der PostgreSQL Community Association; Nutzung nach der Markenrichtlinie (https://www.postgresql.org/about/policies/trademarks/) |
| `Microsoft_SQL_Server_Logo.svg` | https://de.wikipedia.org/wiki/Datei:Microsoft_SQL_Server_Logo.svg | Marke der Microsoft Corporation; Microsoft bietet keinen offiziellen Download an |

Die Logos kennzeichnen nur, mit welchem Datenbankserver eine Datenquelle verbunden ist. IT-Desk steht in keiner Verbindung zu den Markeninhabern.

## Sitzungstypen

Die Symbole unter `simple-icons/` stammen aus [Simple Icons](https://simpleicons.org) 16.39.0 (die SVG-Dateien stehen unter CC0). Die Marken gehören den jeweiligen Herstellern. In der App liegen sie in `VendorLogos.axaml`: weißes Symbol auf einer Kachel in Herstellerfarbe, bei TeamViewer und Kubernetes das Symbol direkt in Farbe. Neue Logos dort ergänzen und in `VendorLogo.KeyFor` zuordnen.

| Datei | Hersteller | Verwendet für |
|---|---|---|
| `teamviewer.svg` | TeamViewer SE | TeamViewer |
| `anydesk.svg` | AnyDesk Software GmbH | AnyDesk |
| `rustdesk.svg` | Purslane Ltd. (RustDesk) | RustDesk |
| `citrix.svg` | Cloud Software Group (Citrix) | Citrix |
| `mikrotik.svg` | MikroTik | WinBox |
| `proxmox.svg` | Proxmox Server Solutions GmbH | VM-Konsole (Proxmox) |
| `vmware.svg` | Broadcom (VMware) | VM-Konsole (ESXi) |
| `mysql.svg` | Oracle (MySQL) | Datenbank (MySQL) |
| `docker.svg` | Docker, Inc. | Container (Docker) |
| `kubernetes.svg` | The Linux Foundation | Container (kubectl) |

Ohne Logo (eigene Symbole): Splashtop, NoMachine, X2Go, Chrome Remote Desktop, Hyper-V, Azure, AWS – dafür gab es kein frei verfügbares Symbol in Simple Icons.

Ein selbst gewähltes Symbol oder Bild einer Sitzung hat Vorrang vor dem Herstellerlogo.
