# Programm- und Datenbank-Updates (Konzept)

Ziel: Updates sollen sicher ankommen, Datenbanken kontrolliert migrieren, und **ältere Programmversionen dürfen nach einer Migration nicht mehr schreibend auf die Datenbank zugreifen**.

Status:

- **Umgesetzt**:
  - Programm-Updates mit signiertem Manifest, SHA-256, Kein-Downgrade, Kanälen, Richtlinie und Installation beim Beenden. Bedienung siehe [RELEASES.md](RELEASES.md).
  - Velopack-Installer für Windows: Installation pro Benutzer ohne Adminrechte, Delta-Updates, Rückfall. Die eigene Signatur bleibt maßgeblich (Abschnitt 1a).
  - `.itdesk`: Versionsprüfung, Migration mit automatischem Backup, `min_app_version`.
  - `JsonExtensionData` in allen verschlüsselten Payloads (Ordner, Sitzungen, SSH-Schlüssel, Hervorhebungsregeln).
  - Team-Datenbanken (Abschnitt 2): `schema_info`, Row-Level-Security-Sperre, Migrationen mit Prüfsumme und Sperre, Update-Aufforderung im Client. Stand und Abweichungen siehe Abschnitt 2a.
- **Offen**:
  - Velopack für Linux (AppImage) und macOS (signiertes, notarisiertes `.app`), MSI für Intune/GPO.
  - Authenticode-Signatur von `ITDesk.exe` und `Setup.exe` (Zertifikat nötig).
  - Offline-Kopie einer Team-Datenbank nur lesend öffnen, wenn das Programm zu alt ist (Abschnitt 2a).

---

## 1. Programm-Updates

| Punkt | Umsetzung |
|---|---|
| Verteilung | **Velopack** (Windows/macOS/Linux) mit Delta-Paketen; zusätzlich MSI für verwaltete Umgebungen (Intune/GPO) |
| Echtheit | Code-Signing (Authenticode, Apple Notarisierung). Zusätzlich ein **eigener Ed25519-Schlüssel**: Das Release-Manifest (Version, SHA-256 jeder Datei) ist signiert, der öffentliche Schlüssel ist fest in der App. Ein Update wird nur installiert, wenn Signatur **und** Hash passen. Geheimer Schlüssel offline/HSM, nie im CI-Klartext |
| Transport | Nur HTTPS, feste Update-URL in der App (nicht aus der Datenbank oder Datei lesbar → kein Umleiten auf fremde Server) |
| Kein Downgrade | Manifest-Version muss größer als die installierte sein (verhindert Rollback-Angriffe auf alte, verwundbare Versionen) |
| Zeitpunkt | Herunterladen im Hintergrund, **installieren erst beim Beenden/Neustart**. Nie während offene Sitzungen laufen |
| Hinweis | Ist ein Update geladen und geprüft, zeigt IT-Desk ein Fenster mit Version und Neuerungen (`notes` aus dem signierten Manifest). „Beim Beenden installieren“ oder „Noch nicht“. Bei automatischer Prüfung einmal pro Version, bei Sicherheitsupdates immer. Nach der Installation einmal „IT-Desk wurde aktualisiert“ mit denselben Neuerungen |
| Kanäle | `stable` und `beta`. Admins können Auto-Update per Richtlinie abschalten oder eine Version festpinnen |
| Rückfall | Vorherige Version bleibt bis zum erfolgreichen Start der neuen erhalten. Startet die neue nicht, wird zurückgerollt |

## 1a. Velopack und die eigene Signatur

Velopack übernimmt Installation, Delta-Pakete und das Austauschen der Dateien. **Woher** ein Update kommt und **ob** es echt ist, entscheidet weiter IT-Desk:

- Velopack bekommt keine Update-Adresse. Die einzige Quelle ist `SignedManifestSource` ([VelopackUpdates.cs](../src/ITDesk.App/Services/VelopackUpdates.cs)). Sie liefert nur Pakete aus dem Abschnitt `velopack` des **bereits geprüften** Manifests (Signatur, Kanal, kein Downgrade, Richtlinie).
- Jedes Paket wird von der HTTPS-Adresse aus dem Manifest geladen (nur erlaubte Hosts) und gegen Größe und SHA-256 aus dem Manifest geprüft. Velopack prüft danach zusätzlich selbst.
- Die `releases.win.json` von Velopack liest die App nie. Sie liegt nur am Release, damit `vpk` beim nächsten Release das Delta berechnen kann.
- Automatisches Installieren beim Start ist abgeschaltet (`SetAutoApplyOnStartup(false)`). Installiert wird wie bisher erst beim Beenden.
- Delta oder Voll: Velopack nimmt das Delta-Paket, wenn es genau auf die installierte Version passt, sonst das Vollpaket.
- Ältere Programmversionen kennen den Abschnitt `velopack` nicht und ignorieren ihn. In `assets` finden sie weiter ein Paket für sich: den `Setup.exe`-Installer. Bestehende Installationen (z. B. 0.1.x aus dem ZIP) wechseln so beim nächsten Update auf die installierte Variante. Die alte ZIP-Kopie bleibt liegen und kann gelöscht werden.

**Rückfall** ([UpdateHealth.cs](../src/ITDesk.Core/Updates/UpdateHealth.cs)):

1. Vor dem Laden eines Updates sichert IT-Desk das Vollpaket der laufenden Version nach `%LOCALAPPDATA%\IT-Desk\updates\rollback\`.
2. Beim Beenden schreibt IT-Desk `updates\health.json` (neue Version, Vorversion, gesichertes Paket). Danach installiert Velopack.
3. Jeder Start der neuen Version zählt mit. Als bewährt gilt sie, wenn das Fenster 30 s läuft oder das Programm sauber beendet wird. Dann wird die Sicherung gelöscht.
4. Startet sie **zweimal** ohne das, setzt der **dritte** Start auf die gesicherte Vorversion zurück und startet neu. Die fehlerhafte Version wird danach nicht mehr angeboten, erst die nächste.
5. Ließ sich ein Update gar nicht installieren (es läuft weiter die alte Version), wird diese Version ebenfalls übersprungen.

Grenzen:
- Stürzt die neue Version ab, **bevor** `Main` läuft (z. B. fehlende native DLL), greift der Rückfall nicht. Dann hilft nur der Installer der Vorversion.
- Der Rückfall ist ein Downgrade. Das Paket stammt aber aus der eigenen, zuvor geprüften Installation, nicht aus dem Netz.

## 2. Datenbank-Versionierung

Jede Team-Datenbank bekommt eine Verwaltungstabelle:

```sql
itdesk_schema (
    schema_version      int      -- aktueller Stand, z. B. 7
    min_client_version  text     -- älteste erlaubte Programmversion, z. B. '0.9.0'
    min_client_schema   int      -- ältester Schema-Stand, mit dem Clients noch schreiben dürfen
)
itdesk_migrations (id, name, checksum, applied_at, applied_by, app_version)
```

### Ablauf beim Verbinden

1. Client liest `itdesk_schema`.
2. **Schema neuer als der Client kennt** oder **Client älter als `min_client_version`**:
   - keine Verbindung, Meldung „Diese Datenbank wurde aktualisiert. Bitte IT-Desk auf Version X aktualisieren“ mit direktem Update-Knopf.
   - Der Offline-Cache bleibt lesbar (nur lesen). Lokale, noch nicht übertragene Änderungen bleiben in der Outbox und gehen **nicht verloren**; sie werden nach dem Update synchronisiert.
3. **Schema älter als der Client erwartet**:
   - Normale Benutzer: „Die Datenbank muss von einem Administrator aktualisiert werden“, weiter mit dem alten Stand, falls kompatibel (siehe Expand/Contract).
   - Administratoren: Assistent „Datenbank aktualisieren“.

### Serverseitige Sperre (nicht nur im Client)

Eine Prüfung nur im Programm reicht nicht: Eine alte Version kennt die neue Regel ja nicht. Deshalb wird die Sperre **in der Datenbank** erzwungen:

- Jeder Client meldet beim Verbindungsaufbau seinen Schema-Stand:
  - PostgreSQL: `SET itdesk.client_schema = '7'`
  - SQL Server: `sp_set_session_context 'itdesk_schema', 7`
- **Row-Level-Security** prüft bei jedem Lese- und Schreibzugriff `client_schema >= min_client_schema`:
  - PostgreSQL: Policies auf allen Tabellen
  - SQL Server: Security Policy mit Prädikatfunktion
- Damit sieht ein veralteter Client nach einer Migration nichts mehr und kann nichts schreiben. Das gilt auch, wenn er die Prüfung gar nicht kennt, weil er den Wert dann nicht setzt.
- Diese Sperre ist ab der **ersten** Team-Version Pflicht, damit jede spätere Version davon profitiert.

### Migrationen sicher ausführen

- **Nur vorwärts, nummeriert, mit Prüfsumme.** Eine bereits angewendete Migration, deren Prüfsumme nicht mehr stimmt, bricht den Vorgang ab (Schutz vor manipulierten Skripten).
- **Exklusive Sperre**, damit nie zwei Clients gleichzeitig migrieren:
  - PostgreSQL: `pg_advisory_lock`
  - SQL Server: `sp_getapplock`
- **Transaktion:**
  - PostgreSQL: auch DDL transaktional, also alles oder nichts.
  - SQL Server: pro Schritt, wo möglich.
- **Getrennte Rechte:**
  - Normale Benutzer haben **keine DDL-Rechte**.
  - Migrationen laufen mit einem eigenen Admin-Login. Es wird nur dafür abgefragt und nicht gespeichert.
- **Backup-Hinweis** vor jeder Migration (bei SQL Server optional `BACKUP DATABASE … COPY_ONLY`), Eintrag ins Audit-Log.
- **Expand/Contract**, damit Teams nicht alle gleichzeitig updaten müssen:
  1. *Expand*: nur hinzufügen (neue Spalten/Tabellen, optional). Version N−1 arbeitet weiter, `min_client_schema` bleibt.
  2. Programm-Rollout abwarten.
  3. *Contract*: Altes entfernen, erst **dann** `min_client_schema` bzw. `min_client_version` anheben, damit alte Clients gesperrt sind.
- Inhalte liegen verschlüsselt in JSON-Payloads. Viele Erweiterungen (z. B. Symbol, Farbe) brauchen daher **keine** Schemaänderung. Damit eine ältere Version unbekannte Felder beim Speichern nicht verwirft, werden unbekannte JSON-Felder unverändert mitgeschrieben (`JsonExtensionData`). Ist das nicht möglich, wird `min_client_schema` angehoben.

## 2a. Stand der Umsetzung (PostgreSQL und SQL Server)

| Punkt | Stand |
|---|---|
| Verwaltungstabellen | `itdesk.schema_info` (`schema_version`, `min_client_schema`, `min_app_version`) und `itdesk.migrations` (Version, Prüfsumme) |
| Serverseitige Sperre | PostgreSQL: Verbindungsoption `itdesk.client_schema` + Policies auf `folders`, `entries`, `objects`, `vault`. SQL Server: `SESSION_CONTEXT` + Security Policy (Filter- und Block-Prädikate). `schema_info` bleibt lesbar, damit veraltete Clients ihre Lage erkennen |
| Prüfung beim Verbinden | `SchemaInfo.ClientTooOld`: Schema-Stand unter `min_client_schema` **oder** Version unter `min_app_version` → `ClientTooOldException` |
| Migration während der Sitzung | Sieht ein verbundener Client den Team-Schlüssel plötzlich nicht mehr (die Sperre greift nach einer Migration), liest er `schema_info` und meldet „bitte aktualisieren“ statt „Schlüssel fehlt“ |
| Update-Aufforderung | Bei `ClientTooOldException` (Team-Datenbank oder Datei) fragt das Hauptfenster „Jetzt nach Updates suchen?“ und lädt das Update direkt. Liegt schon ein geprüftes Update bereit, wird es zum Installieren beim Beenden vorgemerkt. Mit Richtlinie `updatesDisabled` lautet der Hinweis, dass die IT verteilt |
| Statusleiste | Zeigt „IT-Desk X erforderlich“, bis ein Update gefunden ist |
| Schema neuer als bekannt | Sperrt **nicht** allein. In der Expand-Phase arbeiten ältere Clients weiter. Gesperrt wird erst über `min_client_schema` bzw. `min_app_version` (Contract) |
| Schema älter als erwartet | Meldung „Server einrichten mit dem Einrichtungskonto ausführen“. Der Einrichtungsassistent migriert (Sperre + Prüfsumme) |

Regel für die Contract-Phase: Wer `min_client_schema` anhebt, hebt `min_app_version` auf die erste passende Programmversion mit an. Nur dann kann die Meldung eine konkrete Version nennen.

Noch offen: Ist das Programm zu alt, öffnet IT-Desk die Offline-Kopie derzeit **nicht**, auch nicht nur lesend. Offene Änderungen in der Outbox bleiben aber erhalten und werden nach dem Update übertragen.

## 3. Lokale `.itdesk`-Datei

Für die lokale Datei gilt dasselbe in klein:

- Ist `user_version` neuer, als die App kennt, wird die Datei abgelehnt. Das ist **umgesetzt**.
- Ist sie älter, wird sie beim Öffnen migriert. Davor legt IT-Desk automatisch eine Kopie `Name.itdesk.v<alt>.bak` an.
- Zusätzlicher Meta-Eintrag `min_app_version`: ab dieser Programmversion darf die Datei geschrieben werden. Ältere Versionen öffnen sie höchstens **nur lesend**.

## 4. Reihenfolge der Umsetzung

1. ~~`JsonExtensionData` in den Payloads (betrifft schon die lokale Datei).~~ ✅ Unbekannte Felder landen im Modell (`ItemBase.UnknownFields`) und werden beim Speichern mitgeschrieben. Grenze: Felder **innerhalb** verschachtelter Objekte (z. B. einer Portweiterleitung) gehen weiter verloren. Für solche Erweiterungen `min_client_schema` bzw. `min_app_version` anheben.
2. ~~Migrationsrahmen für `.itdesk`: automatisches Backup, `min_app_version`.~~ ✅
3. ~~Mit Phase 2 (PostgreSQL/SQL Server): `itdesk_schema`, Row-Level-Security-Sperre, Admin-Migrationsassistent.~~ ✅ Die Tabelle heißt `itdesk.schema_info`, siehe 2a.
4. ~~Velopack mit eigener Manifest-Signatur, sobald es Installer gibt.~~ ✅ Windows, siehe 1a.
