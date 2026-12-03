# Releases & Updates ausrollen

Ablauf, wie eine neue IT-Desk-Version gebaut, signiert und an die Installationen verteilt wird. Die Sicherheitsregeln dahinter stehen in [UPDATES.md](UPDATES.md).

## Überblick

```
Tag v1.2.3 pushen ──► GitHub Actions (release.yml)
                       ├─ Tests
                       ├─ Native-AOT-Build: win-x64, linux-x64, osx-arm64
                       ├─ Pakete: ITDesk-1.2.3-<plattform>.zip / .tar.gz
                       ├─ itdesk-manifest.json (Version, Größe, SHA-256 je Paket) – UNSIGNIERT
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
4. Manifest lokal signieren:
   ```powershell
   gh release download v1.2.3 -p "itdesk-manifest.json" -D rel
   dotnet run --project tools/ReleaseTool -- sign --key C:\sicher\itdesk-update-key.txt --manifest rel\itdesk-manifest.json
   dotnet run --project tools/ReleaseTool -- verify --pub <öffentlicher-schlüssel> --manifest rel\itdesk-manifest.json
   gh release upload v1.2.3 rel\itdesk-manifest.json.sig
   ```
5. Entwurf veröffentlichen:
   ```powershell
   gh release edit v1.2.3 --draft=false
   ```
6. Nur bei Beta: Manifest und Signatur zusätzlich an das Sammel-Release `channel-beta` hängen. Dieses Pre-Release wird einmalig angelegt und dient nur als feste Adresse.
   ```powershell
   gh release upload channel-beta rel\itdesk-manifest.json rel\itdesk-manifest.json.sig --clobber
   ```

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

## Installation beim Beenden

| Paket | Verhalten |
|---|---|
| `.msi` | `msiexec /i … /passive /norestart` nach dem Schließen |
| `.exe` (Installer) | Installer wird gestartet |
| `.zip`, `.tar.gz`, `.AppImage`, `.dmg` | Geprüftes Paket wird im Explorer/Finder gezeigt (portable Installation, manuelles Ersetzen) |

Heruntergeladene Pakete liegen unter `%LOCALAPPDATA%\IT-Desk\updates\<version>\`. Veraltete Pakete räumt die App beim Start auf.

**Ausblick:** Mit eigenen Installern wird das Austauschen über **Velopack** erledigt (Delta-Updates, Rückfall auf die Vorversion, wenn die neue nicht startet). Das Manifest und die Signaturprüfung bleiben gleich. Velopack ist ein zusätzliches NuGet-Paket und wird erst nach Freigabe eingebunden.

## Datenformat und alte Programmversionen

- `.itdesk`-Dateien tragen ihr Format in `PRAGMA user_version`, derzeit **2**. Eine ältere App lehnt neuere Dateien ab.
- Beim Öffnen einer älteren Datei:
  - Migration erst **nach** erfolgreichem Entsperren.
  - Vorher wird automatisch eine Kopie `Datei.itdesk.v1.bak` angelegt.
- Meta-Eintrag `min_app_version` (aktuell `0.1.0`, Konstante `ItDeskFile.MinAppVersion`): Programme unterhalb dieser Version öffnen die Datei nicht und melden „Bitte IT-Desk aktualisieren“. Anheben in der Contract-Phase, siehe [UPDATES.md](UPDATES.md).

## Versionsnummer

- Die Version steht in `Directory.Build.props` (`<Version>`) und gilt für lokale Builds.
- Die Pipeline überschreibt sie aus dem Tag (`-p:Version=1.2.3`).
- Die App zeigt sie in der Statusleiste und unter Hilfe.
