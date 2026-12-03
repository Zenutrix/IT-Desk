# Programm- und Datenbank-Updates (Konzept)

Ziel: Updates sollen sicher ankommen, Datenbanken kontrolliert migrieren, und **ältere Programmversionen dürfen nach einer Migration nicht mehr schreibend auf die Datenbank zugreifen**.

Status:

- **Umgesetzt**:
  - Programm-Updates mit signiertem Manifest, SHA-256, Kein-Downgrade, Kanälen, Richtlinie und Installation beim Beenden. Bedienung siehe [RELEASES.md](RELEASES.md).
  - `.itdesk`: Versionsprüfung, Migration mit automatischem Backup, `min_app_version`.
- **Offen**:
  - Velopack-Installer (Delta, Rückfall).
  - `JsonExtensionData` in den Payloads.
  - Team-Datenbanken (Abschnitt 2).

---

## 1. Programm-Updates

| Punkt | Umsetzung |
|---|---|
| Verteilung | **Velopack** (Windows/macOS/Linux) mit Delta-Paketen; zusätzlich MSI für verwaltete Umgebungen (Intune/GPO) |
| Echtheit | Code-Signing (Authenticode, Apple Notarisierung). Zusätzlich ein **eigener Ed25519-Schlüssel**: Das Release-Manifest (Version, SHA-256 jeder Datei) ist signiert, der öffentliche Schlüssel ist fest in der App. Ein Update wird nur installiert, wenn Signatur **und** Hash passen. Geheimer Schlüssel offline/HSM, nie im CI-Klartext |
| Transport | Nur HTTPS, feste Update-URL in der App (nicht aus der Datenbank oder Datei lesbar → kein Umleiten auf fremde Server) |
| Kein Downgrade | Manifest-Version muss größer als die installierte sein (verhindert Rollback-Angriffe auf alte, verwundbare Versionen) |
| Zeitpunkt | Herunterladen im Hintergrund, **installieren erst beim Beenden/Neustart**. Nie während offene Sitzungen laufen |
| Kanäle | `stable` und `beta`. Admins können Auto-Update per Richtlinie abschalten oder eine Version festpinnen |
| Rückfall | Vorherige Version bleibt bis zum erfolgreichen Start der neuen erhalten. Startet die neue nicht, wird zurückgerollt |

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

## 3. Lokale `.itdesk`-Datei

Für die lokale Datei gilt dasselbe in klein:

- Ist `user_version` neuer, als die App kennt, wird die Datei abgelehnt. Das ist **umgesetzt**.
- Ist sie älter, wird sie beim Öffnen migriert. Davor legt IT-Desk automatisch eine Kopie `Name.itdesk.v<alt>.bak` an.
- Zusätzlicher Meta-Eintrag `min_app_version`: ab dieser Programmversion darf die Datei geschrieben werden. Ältere Versionen öffnen sie höchstens **nur lesend**.

## 4. Reihenfolge der Umsetzung

1. `JsonExtensionData` in den Payloads (betrifft schon die lokale Datei).
2. Migrationsrahmen für `.itdesk`: automatisches Backup, `min_app_version`.
3. Mit Phase 2 (PostgreSQL/SQL Server): `itdesk_schema`, Row-Level-Security-Sperre, Admin-Migrationsassistent.
4. Velopack mit eigener Manifest-Signatur, sobald es Installer gibt.
