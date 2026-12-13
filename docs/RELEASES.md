# Releases & Updates ausrollen

Ablauf, wie eine neue IT-Desk-Version gebaut, signiert und an die Installationen verteilt wird. Die Sicherheitsregeln dahinter stehen in [UPDATES.md](UPDATES.md).

## Überblick

```
Tag v1.2.3 pushen ──► GitHub Actions (release.yml)
                       ├─ Tests
                       ├─ Native-AOT-Build: win-x64, linux-x64, osx-arm64 (macOS optional: fehlt es, entsteht der Entwurf ohne)
                       ├─ Pakete: ITDesk-1.2.3-<plattform>.zip / .tar.gz
                       ├─ Windows zusätzlich (Velopack): ITDesk-1.2.3-win-x64-Setup.exe,
                       │  ITDesk-1.2.3-full.nupkg, ITDesk-1.2.3-delta.nupkg, releases.win.json
                       ├─ Backup-Dienst: itdesk-backup-service-1.2.3-win-x64.zip / -linux-x64.tar.gz
                       │  (Programm + Installationsskript; nicht im Update-Manifest der App)
                       ├─ itdesk-manifest.json (Version, Größe, SHA-256 je Paket, auch Velopack) – UNSIGNIERT
                       └─ Release als ENTWURF
Release-Verantwortliche/r (lokal)
                       ├─ Manifest herunterladen, prüfen
                       ├─ itdesk-release sign  → itdesk-manifest.json.sig
                       ├─ Signatur an den Entwurf hängen
                       └─ Release veröffentlichen
IT-Desk-Installationen
                       ├─ prüfen beim Start (max. 1× in 20 h) bzw. über Hilfe → Nach Updates suchen
                       ├─ Signatur ✔, Version > installiert ✔, Paket-Host erlaubt ✔
                       ├─ laden im Hintergrund, SHA-256 ✔
                       └─ installieren beim Beenden (nie während offener Sitzungen)
```

Die App liest das Manifest immer von einer **fest eingebauten** Adresse:

| Kanal | Adresse |
|---|---|
| stable | `https://github.com/Zenutrix/IT-Desk/releases/latest/download/itdesk-manifest.json` (+ `.sig`) |
| beta | `https://github.com/Zenutrix/IT-Desk/releases/download/channel-beta/itdesk-manifest.json` (+ `.sig`) |

„latest“ zeigt bei GitHub automatisch auf das neueste **nicht** als Vorabversion markierte Release.

## Einmalig: Signaturschlüssel anlegen

```powershell
dotnet run --project tools/ReleaseTool -- keygen --out C:\sicher\itdesk-update-key.txt
```

- Die Datei enthält den **geheimen** Schlüssel. Er gehört in einen Passwortmanager oder auf ein Offline-Medium, nie ins Repository und nicht als Klartext-Secret in die CI.
- Der ausgegebene **öffentliche** Schlüssel wird in [UpdateService.cs](../src/ITDesk.App/Services/UpdateService.cs) bei `PublicKey` eingetragen und mit dem nächsten Release ausgeliefert. Solange er leer ist, ist die Update-Prüfung abgeschaltet.
- Schlüsselwechsel: neuen öffentlichen Schlüssel mit einem Release ausliefern, das noch mit dem **alten** Schlüssel signiert ist. Ab dem Folgerelease mit dem neuen signieren.

## Ein Release erstellen

1. Änderungen für die Release-Notizen in `docs/release-notes/<version>.md` eintragen (eine Zeile pro Punkt). Die ersten Punkte zeigt die App beim Update an.
2. Tag setzen und pushen:
   ```powershell
   git tag v1.2.3
   git push origin v1.2.3
   ```
   Vorabversionen bekommen ein Suffix: `v1.3.0-beta.1`. Sie landen als Pre-Release und nur im Beta-Kanal.
3. Warten, bis der Workflow **Release** fertig ist. Danach existiert ein Release-Entwurf mit Paketen, `itdesk-manifest.json` und `SHA256SUMS.txt`.
4. Manifest lokal signieren, im Repository-Ordner (`git` und `gh` müssen angemeldet sein):
   ```powershell
   gh release download v1.2.3 -p "itdesk-manifest.json" -p "itdesk-server-setup.sh" -p "itdesk-backup-service-linux-x64.tar.gz" -D rel
   dotnet run --project tools/ReleaseTool -- sign --key C:\sicher\itdesk-update-key.txt --manifest rel\itdesk-manifest.json
   dotnet run --project tools/ReleaseTool -- verify --pub <öffentlicher-schlüssel> --manifest rel\itdesk-manifest.json
   gh release upload v1.2.3 rel\itdesk-manifest.json.sig
   ```
   `sign` signiert nur, wenn alle Herkunftsprüfungen bestehen:
   - Das Manifest nennt Repository, Commit und CI-Lauf, und alle Paket-Adressen zeigen auf dieses Release.
   - Der Tag zeigt auf genau diesen Commit, und der Commit liegt auf `main`.
   - Der CI-Lauf ist der erfolgreiche Workflow **Release** für diesen Commit.
   - Größe und SHA-256 jedes Pakets stimmen mit den Artefakten des CI-Laufs überein. Die Artefakte lädt `sign` selbst mit `gh run download`; mit `--artifacts <ordner>` lassen sich bereits geladene angeben.

   So fällt ein nachträglich veränderter Release-Entwurf auf, bevor er eine gültige Signatur bekommt.
5. Entwurf veröffentlichen:
   ```powershell
   gh release edit v1.2.3 --draft=false
   ```
6. Nur bei Beta: Manifest, Signatur und die Downloads mit festem Namen zusätzlich an das Sammel-Release `channel-beta` hängen. Dieses Pre-Release wird einmalig angelegt und dient nur als feste Adresse – für die Update-Prüfung der App und für die `curl`-Befehle im Wiki.
   ```powershell
   gh release upload channel-beta rel\itdesk-manifest.json rel\itdesk-manifest.json.sig rel\itdesk-server-setup.sh rel\itdesk-backup-service-linux-x64.tar.gz --clobber
   ```
   Bei einem stabilen Release ist nichts zu tun: `…/releases/latest/download/<Datei>` zeigt automatisch darauf.
7. Website: In `website/download.html` und im Abschnitt `#download-kurz` von `website/index.html` Version, Datum und
   Dateigrößen anpassen (`gh release view v1.2.3 --json assets`), ebenso den Hinweis oben auf der Startseite und
   `softwareVersion` im JSON-LD. Das Wiki stellt sich selbst um: `python website/tools/build_wiki.py` nimmt die neueste
   Version aus `docs/release-notes` für alle Download-Links und Befehle und bietet ältere in der Versionswahl an.
   Danach `python website/tools/check_site.py` und die Website hochladen.

## Wichtige Updates erzwingen

```powershell
dotnet run --project tools/ReleaseTool -- manifest --version 1.2.4 --dir dist --base-url <url> --critical 1.2.4
```

Mit `--critical` meldet die App ältere Versionen als „wichtiges Sicherheitsupdate“. Eine **Datei** sperrt alte Versionen über `min_app_version` (siehe unten).

## Verwaltete Umgebungen (Intune, GPO)

Administratoren legen `%ProgramData%\IT-Desk\policy.json` an. Benutzer haben dort nur Leserechte.

```json
{
  "updatesDisabled": true,
  "channel": "stable",
  "pinnedVersion": "1.2.3"
}
```

| Feld | Wirkung |
|---|---|
| `updatesDisabled` | Keine automatische Prüfung. „Nach Updates suchen“ meldet, dass die IT zentral verteilt |
| `channel` | Kanal fest vorgegeben, Benutzer können ihn nicht ändern |
| `pinnedVersion` | Höchstens bis zu dieser Version aktualisieren |

Eine defekte `policy.json` schaltet Updates sicherheitshalber ab.

## Installer (Windows, Velopack)

- `ITDesk-<version>-win-x64-Setup.exe` installiert **pro Benutzer** nach `%LOCALAPPDATA%\ITDesk`, ohne Adminrechte.
- Verknüpfungen im Startmenü und auf dem Desktop, mit dem IT-Desk-Logo aus `ITDesk.exe`. Der Installer selbst trägt das Logo über `--icon`.
- Während der Installation zeigt Setup das Startbild [assets/installer/setup-splash.png](../assets/installer/setup-splash.png) (640 × 300, aus dem Logo-Paket) mit hellblauem Fortschrittsbalken (`--splashImage`, `--splashProgressColor`). Velopack installiert mit einem Klick, ohne Assistenten-Seiten.
- Deinstallieren über Windows-Einstellungen → Apps.
- Gebaut wird im Workflow mit `vpk` (dotnet-Tool, Version fest im Workflow). Ablauf:
  1. `vpk download github` holt das Vollpaket des letzten veröffentlichten Releases.
  2. `vpk pack` erzeugt Setup, Vollpaket und das Delta von der Vorversion. Beim ersten Velopack-Release gibt es kein Delta.
  3. `itdesk-release manifest` übernimmt Voll- und Delta-Paket aus `releases.win.json` in den Abschnitt `velopack` des Manifests. Die Prüfsummen berechnet es selbst und gleicht sie mit `vpk` ab.
- **Signiert wird wie bisher nur das Manifest** (Schritt 4 oben). Damit sind auch die Velopack-Pakete abgedeckt. `releases.win.json` wird von der App nie gelesen.
- Delta-Pakete funktionieren nur von der direkten Vorversion aus. Wer weiter zurückliegt, bekommt automatisch das Vollpaket.
- Lokal ausprobieren (nur packen, nichts installieren):
  ```powershell
  dotnet tool install -g vpk --version 1.2.161
  dotnet publish src/ITDesk.App -c Release -r win-x64 -o publish
  vpk pack --packId ITDesk --packVersion 0.1.1 --packDir publish --mainExe ITDesk.exe --packTitle IT-Desk --packAuthors IT-Desk --icon src/ITDesk.App/Assets/itdesk.ico --splashImage assets/installer/setup-splash.png --splashProgressColor "#65B4FF" --channel win --noPortable -o vpk
  ```
- Authenticode-Signatur (optional, Zertifikat nötig): `vpk pack … --signParams "/fd sha256 /tr <timestamp-url> /td sha256 /f <zertifikat>"` bzw. `--azureTrustedSignFile`. Nicht eingerichtet.

## Installation beim Beenden

| Paket | Verhalten |
|---|---|
| Velopack (installierte Version) | Delta- oder Vollpaket aus dem signierten Manifest, geprüft geladen; nach dem Schließen tauscht Velopack die Dateien aus. Rückfall bei wiederholtem Absturz, siehe [UPDATES.md](UPDATES.md) Abschnitt 1a |
| `.msi` | `msiexec /i … /passive /norestart` nach dem Schließen |
| `.exe` (Installer) | Installer wird gestartet |
| `.zip`, `.tar.gz`, `.AppImage`, `.dmg` | Geprüftes Paket wird im Explorer/Finder gezeigt (portable Installation, manuelles Ersetzen) |

Heruntergeladene Pakete liegen unter `%LOCALAPPDATA%\IT-Desk\updates\<version>\`. Veraltete Pakete räumt die App beim Start auf. Velopack-Pakete legt Velopack in seinem eigenen `packages`-Ordner der Installation ab.

Ältere Versionen ohne Velopack (z. B. 0.1.x aus dem ZIP) bekommen über `assets` den Setup-Installer. Er wird beim Beenden gestartet und richtet die installierte Variante ein. Ab dann laufen Updates über Velopack.

## Performance-Budget in der CI

Der Workflow **CI** hat den Job „Performance-Budget (AOT)“. Er veröffentlicht die App als Native AOT (win-x64) und prüft mit [tools/perf-budget.ps1](../tools/perf-budget.ps1):

| Messung | Budget | Methode ([MESSUNGEN.md](MESSUNGEN.md)) |
|---|---|---|
| Installation | < 120 MiB unkomprimiert (Größe ist zweitrangig, Entscheidung vom 9. Dezember 2026) | Publish-Ordner ohne `*.pdb`/`*.dbg` |
| Kaltstart | < 0,5 s | Prozessstart bis Hauptfenster existiert, Software-Rendering, Median aus 3 Läufen |
| RAM im Leerlauf | < 100 MiB | Working Set 5 s nach dem Fenster, Software-Rendering |

Bei Überschreitung schlägt der Job fehl. Erscheint auf dem Runner kein Fenster, gelten Start und RAM als „nicht messbar“ (Warnung in der Job-Zusammenfassung), die Größe wird trotzdem geprüft. Die Werte stehen in der Zusammenfassung des Laufs.

Lokal nur die Größe prüfen (startet die App nicht):

```powershell
powershell -File tools/perf-budget.ps1 -PublishDir publish -SkipLaunch
```

## Datenformat und alte Programmversionen

- `.itdesk`-Dateien tragen ihr Format in `PRAGMA user_version`, derzeit **2**. Eine ältere App lehnt neuere Dateien ab.
- Beim Öffnen einer älteren Datei:
  - Migration erst **nach** erfolgreichem Entsperren.
  - Vorher wird automatisch eine Kopie `Datei.itdesk.v1.bak` angelegt.
- Meta-Eintrag `min_app_version` (aktuell `0.1.0`, Konstante `ItDeskFile.MinAppVersion`): Programme unterhalb dieser Version öffnen die Datei nicht und bieten direkt die Update-Suche an. Anheben in der Contract-Phase, siehe [UPDATES.md](UPDATES.md).
- Team-Datenbanken: dasselbe über `itdesk.schema_info` (`min_client_schema`, `min_app_version`), serverseitig erzwungen. Stand siehe [UPDATES.md](UPDATES.md) Abschnitt 2a.
- Felder, die eine neuere Version in Datensätze schreibt, bleiben beim Speichern mit einer älteren Version erhalten (`JsonExtensionData`).

## Versionsnummer

- Die Version steht in `Directory.Build.props` (`<Version>`) und gilt für lokale Builds.
- Die Pipeline überschreibt sie aus dem Tag (`-p:Version=1.2.3`).
- Die App zeigt sie in der Statusleiste und unter Hilfe.
