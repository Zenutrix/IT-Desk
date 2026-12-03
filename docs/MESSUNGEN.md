# IT-Desk – Messungen

## 2026-12-03 · Native-AOT-Machbarkeit (Phase 0)

Umgebung: Windows 11 Pro (26200), win-x64, .NET SDK 10.0.404, Avalonia 12.2.1, Release-Build.

### Bibliotheken unter Native AOT (`tools/AotProbe`)

| Bibliothek | Version | AOT läuft | AOT-Warnungen |
|---|---|---|---|
| Microsoft.Data.Sqlite + Dapper.AOT | 11.0.0 / Dapper 2.1.100 | ✅ (In-Memory-DB, Insert + Query) | 0 |
| Npgsql (Slim-Builder) | 11.0.0 | ✅ | 0 |
| Microsoft.Data.SqlClient | 8.0.0 | ✅ | 27 (UDT, Retry-Konfiguration per Dateiname, Azure-Auth-Erweiterung, System.Configuration) |
| NSec (Argon2id 64 MiB/t=3, AES-256-GCM, X25519) | 26.4.0 | ✅ Argon2id ≈ 60 ms | 0 |
| SSH.NET | 2026.0.1 | ✅ | 0 |
| Devolutions.IronRdp (native) | 2026.12.1 | ✅ | 0 (bringt Natives für win/linux/osx mit) |

Hinweis: Die Prüfung erstellt nur Objekte bzw. nutzt lokale Funktionen. Echte Verbindungen zu PostgreSQL, SQL Server, SSH- und RDP-Servern sind noch nicht getestet.
Die SqlClient-Warnungen betreffen Funktionen, die IT-Desk nicht nutzt (CLR-UDTs, Retry-Logik aus Konfigurationsdatei, Azure-AD-Erweiterung per Reflection). **Bei echten Verbindungstests prüfen**, insbesondere Windows-Authentifizierung.

| | JIT (normal) | Native AOT |
|---|---|---|
| Laufzeit aller Checks | 919–1196 ms | **148 ms** |
| Working Set | 46–47 MB | **19 MB** |

### App-Gerüst (`src/ITDesk.App`, Native AOT)

Größe: **37,6 MB** (ITDesk.exe 19,7 MB + Skia 11,1 MB + ANGLE 5,1 MB + HarfBuzz 1,7 MB). Die Datenbank- und Protokoll-Projekte sind noch leer; mit IronRDP (+9,2 MB), SQLite (+1,9 MB) und den Treibern sind **ca. 55–60 MB** zu erwarten. Komprimiert im Installer entsprechend weniger.

Zeit bis Fenster sichtbar und Speicher 3 s nach Start, je 3 Läufe:

| Rendering | Fenster sichtbar | Working Set | Private Bytes |
|---|---|---|---|
| GPU (ANGLE / Direct3D, Standard) | 144–292 ms | 143 MB | 111 MB |
| Software (`ITDESK_RENDER=software`) | **92–110 ms** | **47 MB** | **18 MB** |

**Erkenntnis:** Rund 95 MB des Speichers entfallen auf den GPU-Treiber (D3D/ANGLE), nicht auf IT-Desk selbst. Mit Software-Rendering liegt die App deutlich unter dem Ziel von 80 MB.
## 2026-12-03 · App mit Tresor, Baum und Detailansicht (Native AOT)

Größe: **42,1 MB** (ITDesk.exe 21,9 MB, Skia 11,1 MB, ANGLE 5,1 MB, SQLite 1,9 MB, HarfBuzz 1,7 MB, libsodium 0,4 MB). 0 AOT-Warnungen.
Demo-Datei (`tools/DemoData`, 11 Einträge) geöffnet, Ruhezustand nach 5 s:

| Rendering | Fenster sichtbar | Working Set | Private Bytes |
|---|---|---|---|
| GPU | 302 ms | 173 MB | 131 MB |
| Software | – | **69 MB** | **34 MB** |

Entsperren (Argon2id 64 MiB) dauert ca. 60–80 ms; danach wird der Argon2-Speicher wieder freigegeben.

**Offen:** Welcher Modus Standard wird, entscheiden wir, wenn eingebettetes RDP läuft (Bildaufbau großer Auflösungen mit CPU- vs. GPU-Rendering messen). Bis dahin ist der Modus per Umgebungsvariable umschaltbar; später als Einstellung.

## 2026-12-03 · Eingebettetes SSH-Terminal (Native AOT)

Größe: **46,2 MB** ohne Debug-Symbole (ITDesk.exe 26,0 MB, Skia 11,1 MB, ANGLE 5,1 MB, SQLite 1,9 MB, HarfBuzz 1,7 MB, libsodium 0,4 MB) – SSH.NET und Terminal kosten +4,1 MB. 0 AOT-Warnungen.

Echter Test gegen einen lokalen Wegwerf-Container (Alpine 3, OpenSSH, `127.0.0.1:2222`):

- Host-Key-Dialog (Fingerabdruck stimmt mit `ssh-keygen -lf` überein), Warnung bei geändertem Schlüssel, Abbruch verweigert die Verbindung
- Anmeldung per Passwort inkl. „Passwort speichern“, Wiederverbinden per Enter, Trennen beim Sperren (serverseitig geprüft)
- `top`, `vi` (alternativer Bildschirm), Truecolor/256 Farben, Unterstreichen/Durchstreichen, CJK, UTF-8 hin und zurück, `stty size` folgt der Fenstergröße
- `seq 1 20000` läuft flüssig durch; Scrollback, Markieren, Kopieren, Strg+C

Speicher (GPU-Rendering) mit einer offenen Sitzung und vollem Scrollback (5 000 Zeilen): **192 MB Working Set / 147 MB privat** (ohne Sitzung 173 / 131 MB) → rund **16 MB je Sitzung**.
