# Administrator-Signaturschlüssel – Umsetzungsplan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Benutzerschlüssel-Bestätigungen und Kettenglieder werden von persönlichen Ed25519-Schlüsseln bestätigter Administratoren signiert statt vom Team-Schlüssel, sodass entfernte Benutzer mit dem alten Team-Schlüssel nichts mehr fälschen können.

**Architecture:** Drei neue bzw. umgebaute Bausteine in `ITDesk.Crypto`: ein vom Benutzer selbst erzeugter Signaturschlüssel in `UserKeyMaterial`, ein signiertes, nur anhängendes Administrator-Log (`AdminLog`) und eine Schlüsselkette v2, deren Glieder ein Administrator aus dem Log signiert. `ServerDataSource` prüft das Log bei Anmeldung und Sync gegen einen lokal gemerkten Stand und nutzt es für alle signierenden Admin-Aktionen. Migration 5 (unveröffentlicht) wird für beide Backends ersetzt.

**Tech Stack:** C# / .NET 10, NSec (Ed25519, Argon2id, XChaCha20-Poly1305), PostgreSQL, SQL Server, Avalonia 12, xUnit.

**Spec:** `docs/superpowers/specs/2026-12-07-admin-signaturschluessel-design.md`

## Global Constraints

- Native AOT: keine Reflection-Serialisierung, Prüfung mit `dotnet publish src/ITDesk.App -c Release -r win-x64 -o %TEMP%\itdesk-aot` (MSVC `bin/Hostx64/x64` im PATH).
- Keine neuen Pakete.
- Code-Bezeichner Englisch, Kommentare und Meldungen Deutsch; Oberfläche duzt.
- Build-Ausgaben nicht über die laufende App: `dotnet build src/ITDesk.App --artifacts-path artifacts\verify`.
- Kein Commit ohne ausdrückliches OK des Benutzers; Commits ohne Claude-Attribution, Identität Zenutrix. Die Pläne-üblichen Commit-Schritte entfallen deshalb; am Ende steht ein Gesamt-Commit nach Freigabe.
- Zero-Knowledge: keine Klartext-Geheimnisse in neuen Spalten; öffentliche Schlüssel, Signaturen und Hashwerte sind zulässig.
- Nach der Umsetzung den Agenten `checker` laufen lassen und seine Befunde abarbeiten.
- Testserver-Passwörter nie ausgeben (`tools/dev-*/.env`).
- SQL-Server-Integrationstests brauchen das Docker-Image; Download nur nach OK des Benutzers. Bis dahin nur PostgreSQL ausführen.

## Review Focus

1. **Gleichzeitige Admin-Aktionen** (zwei Admins befördern/entfernen gleichzeitig): Log-Anhängen und Kettenglied laufen unter `Mode.Exclusive`; `seq` ist Primärschlüssel, der zweite bekommt einen Konflikt statt eines verzweigten Logs.
2. **Rechner war bei mehreren Änderungen offline** (Beförderung, Wechsel, Entfernung des wechselnden Admins): kein Fehlalarm.
3. **Benutzer meldet sich mit gemerktem Passwort und `must_change_password` an**: Signaturschlüssel wird erzeugt und nach dem Passwortwechsel neu verpackt, nicht verloren.
4. **Normaler Benutzer sieht nur die eigene Zeile in `users`**: Prüfung von Log und Kette darf keine fremden Benutzerzeilen brauchen.
5. **Offline-Entsperren** (`UnlockOfflineAsync`) mit Material, das schon einen Signaturschlüssel hat, und mit einem ohne.

---

### Task 1: Signaturschlüssel im Benutzermaterial

**Files:**
- Modify: `src/ITDesk.Crypto/TeamCrypto.cs`, `src/ITDesk.Crypto/Vault.cs`
- Create: `src/ITDesk.Crypto/SigningFingerprint.cs`
- Test: `tests/ITDesk.Core.Tests/AdminSigningTests.cs` (neu)

**Interfaces:**
- Produces:
  - `UserKeyMaterial.SigningPublicKey : byte[]?`, `UserKeyMaterial.WrappedSigningKey : byte[]?` (beide `init`).
  - `TeamCrypto.AddSigningKey(UserKeyMaterial material, string password) : UserKeyMaterial` – erzeugt zufälligen Ed25519-Schlüssel, verpackt ihn mit **demselben** Argon2-Schlüssel (gleiches Salt) wie `WrappedPrivateKey`, AAD `"itdesk:user-signing-key:v1"`. Wirft `WrongPasswordException`, `InvalidOperationException` wenn schon vorhanden.
  - `TeamCrypto.ChangePassword` verpackt beide Teile mit dem neuen Passwort (eine Argon2-Ableitung).
  - `TeamCrypto.Unlock` leitet einmal ab und öffnet beide Teile.
  - `UserPrivateKey.SigningPublicKey : byte[]?`, `UserPrivateKey.Sign(ReadOnlySpan<byte> message) : byte[]` (wirft `InvalidOperationException` ohne Signaturschlüssel).
  - `SigningFingerprint.Of(ReadOnlySpan<byte> signingPublicKey) : string` – SHA-256 über `"itdesk-fingerprint:v1" ‖ key`, erste 10 Byte als Crockford-Base32, Format `XXXX-XXXX-XXXX-XXXX`.
  - `SigningFingerprint.Matches(string expected, ReadOnlySpan<byte> key) : bool` – ignoriert Groß/Klein, Leerzeichen, Bindestriche; Crockford-Verwechsler (O→0, I/L→1).
  - `Vault`: `internal static Key DeriveFromPassword(string password, byte[] salt, int memoryKiB, int passes)` (bisheriges `DeriveKek`, mit derselben Parameterprüfung wie `OpenWithPassword`).

- [ ] **Step 1: Failing tests** in `AdminSigningTests`:
  - `Signaturschluessel_ueberlebt_Passwortwechsel`: `CreateUserKeys("Anna-Passwort-1", 8*1024, 1)` → `AddSigningKey` → `ChangePassword(…, "Anna-Passwort-2")` → `Unlock(…, "Anna-Passwort-2").SigningPublicKey` gleich dem ursprünglichen; Signatur mit `Sign` per NSec gegen `SigningPublicKey` verifizierbar.
  - `Ohne_Signaturschluessel_kann_nicht_signiert_werden`: `Unlock` auf Material ohne → `SigningPublicKey` null, `Sign` wirft `InvalidOperationException`.
  - `AddSigningKey_mit_falschem_Passwort_wirft`: `WrongPasswordException`.
  - `Fingerabdruck_Format_und_Vergleich`: `Of` passt zu `^[0-9A-HJKMNP-TV-Z]{4}(-[0-9A-HJKMNP-TV-Z]{4}){3}$`; `Matches` akzeptiert Kleinschreibung ohne Bindestriche und `O` statt `0`; anderer Schlüssel → false.
- [ ] **Step 2:** `dotnet test tests/ITDesk.Core.Tests --filter AdminSigningTests` → FAIL (Kompilierfehler).
- [ ] **Step 3:** Implementieren wie unter Interfaces.
- [ ] **Step 4:** Gleicher Befehl → PASS; anschließend gesamte Unit-Tests grün.

### Task 2: Administrator-Log

**Files:**
- Create: `src/ITDesk.Crypto/AdminLog.cs`
- Test: `tests/ITDesk.Core.Tests/AdminSigningTests.cs`

**Interfaces:**
- Consumes: `UserPrivateKey.Sign`, `UserPrivateKey.SigningPublicKey` (Task 1).
- Produces:
  - `public enum AdminAction { Add, Remove }` (DB-Text `add`/`remove`).
  - `public sealed record AdminLogEntry(int Seq, AdminAction Action, string Login, byte[]? SigningKey, byte[] PrevHash, string Signer, byte[] Signature)`.
  - `public sealed class AdminRoster` – `int Seq`, `byte[] Hash`, `bool IsAdmin(string login)`, `byte[]? KeyOf(string login)`, `IReadOnlyCollection<string> Logins`. Logins werden klein verglichen.
  - `public sealed class AdminHistory` – `AdminRoster Current`, `AdminRoster At(int seq)` (wirft `ArgumentOutOfRangeException`), `(int Seq, byte[] Hash) Head`.
  - `AdminLog.CreateFirst(string login, UserPrivateKey key) : AdminLogEntry` – seq 1, `PrevHash` 32 Nullbytes, selbst signiert.
  - `AdminLog.Append(AdminRoster current, AdminAction action, string login, byte[]? signingKey, string signerLogin, UserPrivateKey signer) : AdminLogEntry` – wirft `InvalidOperationException` bei: Unterzeichner nicht Admin oder Schlüssel passt nicht; `Add` für vorhandenen Admin; `Add` ohne Schlüssel; `Remove` für Nicht-Admin; `Remove` des letzten Admins.
  - `AdminLog.Verify(IReadOnlyList<AdminLogEntry> entries, (int Seq, byte[] Hash)? pinned) : AdminHistory?` – null, wenn leer, Lücke, falsche Reihenfolge, `PrevHash` falsch, Signatur ungültig, Regel aus `Append` verletzt, oder der gemerkte Eintrag fehlt/abweicht. Eintrag 1 muss `Add` mit `Signer == Login` und Signatur mit dem eigenen Schlüssel sein.
  - Signierte Nachricht: `"itdesk-admins:v1" ‖ int32BE(seq) ‖ prevHash ‖ byte(action) ‖ len-prefixed UTF-8(login klein) ‖ (signingKey oder leer)`. Hash eines Eintrags: SHA-256 über Nachricht ‖ Signatur.

- [ ] **Step 1: Failing tests:**
  - `Log_waechst_nur_mit_Signatur_eines_Admins`: anna (first) fügt bert hinzu, bert entfernt anna → `Verify` liefert `Current.Logins == {bert}`, `At(2).IsAdmin("anna")`.
  - `Veraendertes_oder_gekuerztes_Log_faellt_auf`: Byte in Signatur gekippt, Eintrag 2 weggelassen bei vorhandenem 3, Einträge vertauscht, gemerkter Stand (seq 3, hash) bei nur 2 Einträgen, gemerkter Hash abweichend → jeweils `null`.
  - `Nicht_Admin_kann_nicht_anhaengen`: Eintrag von carol (nie Admin) handgebaut über `Append` mit manipuliertem Roster → `Verify` null; `Append` direkt wirft.
  - `Letzter_Admin_bleibt`: `Append(Remove, "anna")` bei nur anna wirft.
- [ ] **Step 2:** Filter `AdminSigningTests` → FAIL.
- [ ] **Step 3:** Implementieren.
- [ ] **Step 4:** PASS.

### Task 3: Bestätigung der Benutzerschlüssel und Schlüsselkette v2

**Files:**
- Modify: `src/ITDesk.Crypto/KeyChain.cs`, `src/ITDesk.Crypto/TeamCrypto.cs` (Entfernen von `ProvePublicKey`/`CheckPublicKeyProof`)
- Create: `src/ITDesk.Crypto/UserKeyProof.cs`
- Test: `tests/ITDesk.Core.Tests/SecurityHardeningTests.cs` (Kette- und Bestätigungstests ersetzen)

**Interfaces:**
- Consumes: `AdminRoster`, `AdminHistory`, `UserPrivateKey.Sign` (Tasks 1–2).
- Produces:
  - `UserKeyProof.Sign(UserPrivateKey admin, string login, ReadOnlySpan<byte> publicKey) : byte[]` – Nachricht `"itdesk-userkey:v2" ‖ len-prefixed login (klein) ‖ publicKey`.
  - `UserKeyProof.Check(AdminRoster roster, string? signer, byte[]? proof, string login, ReadOnlySpan<byte> publicKey) : bool` – Unterzeichner muss in `roster` Admin sein.
  - `public sealed record KeyChainLink(int Generation, byte[] Commitment, int AdminSeq, string Signer, byte[] Signature)`; `KeyChain.Hash(KeyChainLink) : byte[]`.
  - `KeyChain.Create(int generation, Vault team, AdminRoster roster, string signerLogin, UserPrivateKey signer) : KeyChainLink` – `AdminSeq = roster.Seq`; wirft, wenn Unterzeichner nicht Admin.
  - `KeyChain.Matches(KeyChainLink, Vault) : bool` (nur Commitment).
  - `KeyChain.Verify(IReadOnlyCollection<KeyChainLink> links, AdminHistory admins, (int Generation, byte[] Hash)? trusted, int minAdminSeq, int currentGeneration, Vault current) : KeyChainLink?` – mit `trusted`: Glied dieser Generation muss den Hash haben; jedes Glied danach lückenlos, `AdminSeq ≥ minAdminSeq`, `AdminSeq` nicht fallend, `AdminSeq ≤ admins.Current.Seq`, Signatur von einem Admin in `admins.At(AdminSeq)`. Ohne `trusted`: nur das aktuelle Glied, gleiche Signaturprüfung. Letztes Glied muss `Matches(current)`.
  - Nachricht: `"itdesk-keychain:v2" ‖ int32BE(generation) ‖ commitment ‖ int32BE(adminSeq)`.

- [ ] **Step 1: Failing tests** (alte Tests zur Kette und zu `ProvePublicKey` ersetzen):
  - `Entfernter_Benutzer_kann_keine_Bestaetigung_faelschen`: Bestätigung mit Schlüssel eines Nicht-Admins → `Check` false; echte Admin-Bestätigung für anderen Login/Schlüssel → false; korrekte → true.
  - `Kette_ueber_mehrere_Wechsel_und_spaeter_entfernten_Admin`: anna wechselt g2 (AdminSeq 2, bert hinzugefügt bei 2), bert wechselt g3, bert wird bei seq 3 entfernt → Rechner mit trusted g1/minAdminSeq 2 akzeptiert bis g3.
  - `Rueckdatiertes_Glied_eines_entfernten_Admins_faellt_auf`: bert entfernt bei seq 3, Rechner kennt seq 3 (minAdminSeq 3); bert signiert g2 mit AdminSeq 2 → `Verify` null. Gleiches mit Herabstufung.
  - `Glied_eines_Nicht_Admins_oder_mit_Luecke_faellt_auf`: Signatur von carol, fehlendes g2, fremder Team-Schlüssel am Ende, verändertes Commitment → null.
- [ ] **Step 2:** Filter `SecurityHardeningTests|AdminSigningTests` → FAIL.
- [ ] **Step 3:** Implementieren; `KeyChain`-Doc-Kommentar auf das neue Modell umschreiben.
- [ ] **Step 4:** PASS. `ITDesk.Data.Server` kompiliert noch nicht – das ist erwartet und wird in Task 5 behoben.

### Task 4: Migration 5 für beide Backends ersetzen

**Files:**
- Modify: `src/ITDesk.Data.PostgreSql/PgSchema.cs` (Migration5), `src/ITDesk.Data.SqlServer/SqlSchema.cs` (Migration 5), ggf. `PgBackend.cs`/`SqlBackend.cs`

**Interfaces:**
- Produces (Schema, beide Backends gleichwertig):
  - `itdesk.admin_log(seq int PK, action text CHECK IN ('add','remove'), login text NOT NULL, signing_key bytea NULL CHECK len 32, prev_hash bytea NOT NULL CHECK len 32, signer text NOT NULL, signature bytea NOT NULL CHECK len 64, created_at, created_by)`.
  - `itdesk.key_chain(generation int PK, commitment bytea len 32, admin_seq int NOT NULL, signer text NOT NULL, signature bytea len 64, created_at, created_by)`.
  - `users`: `signing_key bytea NULL (len 32)`, `signing_private bytea NULL`, `key_proof bytea NULL`, `key_proof_by text NULL`.
  - Rechte: `admin_log` und `key_chain` SELECT für READONLY, INSERT für ADMIN, kein UPDATE/DELETE; RLS/Security Policy `client_ok` wie bei `key_chain` heute. Eigene Zeile: Spaltenrecht UPDATE auf `signing_key, signing_private` für READONLY (wie `private_key`).
  - Trigger (PG `BEFORE UPDATE`, SQL Server `AFTER UPDATE` mit Rollback): Ein Nicht-Admin darf `signing_key` nur von NULL auf einen Wert setzen; Ändern eines gesetzten Werts nur durch Admins.
  - Ordnerbindung der Objekte und `min_client_schema = 4` unverändert aus der bisherigen Migration 5 übernehmen.
- Kommentar über der Migration: was sie enthält, und dass sie die unveröffentlichte erste Fassung ersetzt.

- [ ] **Step 1:** PG-Testcontainer neu anlegen, weil die alte Migration 5 eine andere Prüfsumme hat (Datenbank im Docker-Testserver löschen; Ablauf in `tools/dev-postgres` nachsehen, Passwörter nicht ausgeben).
- [ ] **Step 2:** Migrationen schreiben.
- [ ] **Step 3:** `$env:ITDESK_TEST_PG="1"; dotnet test tests/ITDesk.Core.Tests --filter Probe_Setup_And_Bootstrap` – erwartet: die Einrichtung läuft durch; Bootstrap scheitert, solange Task 5 fehlt (Kompilierfehler bis dahin akzeptiert; dann zusammen mit Task 5 prüfen).

### Task 5: Anmeldung, Einrichtung, Übergang und Sync

**Files:**
- Modify: `src/ITDesk.Data.Server/ServerDataSource.cs`, `src/ITDesk.Data.Server/LocalCache.cs`, `src/ITDesk.Data.Server/ServerModels.cs`
- Test: `tests/ITDesk.Core.Tests/ServerScenarios.cs`, `PgDataSourceTests.cs`, `SqlDataSourceTests.cs`

**Interfaces:**
- Consumes: Tasks 1–4.
- Produces:
  - `LocalCache.AdminHead : (int Seq, byte[] Hash)?` (Meta `admin_seq`, `admin_hash`); `ChainHead` wird `(int Generation, byte[] Hash)?` (Meta `chain_gen`, `chain_hash`). `Clear()` behält `chain_gen, chain_hash, admin_seq, admin_hash, login_derived`; `ForgetChain()` löscht alle vier Vertrauenswerte.
  - `OwnRow`/`ReadOwnRowAsync` lesen `signing_key`, `signing_private` in `UserKeyMaterial`.
  - In `ConnectAsync` nach dem Entsperren: fehlt der Signaturschlüssel, `AddSigningKey` mit dem Anmeldepasswort, eigene Zeile aktualisieren (`WHERE login = CurrentUser AND signing_key IS NULL`), neu entsperren.
  - Log und Kette in **einer** Transaktion mit `LockVaultAsync(exclusive: false)` lesen. `AdminLog.Verify(entries, cache.AdminHead)`; bei `null` → `TeamKeyChangedException`.
  - Leeres Log: mit gemerktem `AdminHead` → `TeamKeyChangedException`. Ohne und Rolle Admin → `StartTrustAsync` (ersetzt `StartChainAsync`): exklusive Sperre, erneut prüfen, `CreateFirst`, Glied der aktuellen Generation, `UserKeyProof.Sign` für alle Zeilen ohne gültige Bestätigung, `key_proof_by = login`. Ohne und kein Admin → weiter ohne Prüfung (wie heute ohne Kette).
  - `CheckChain` nutzt `KeyChain.Verify(chain, history, cache.ChainHead, minAdminSeq: cache.AdminHead?.Seq ?? 0, generation, vault)`. Danach `AdminHead` und `ChainHead` merken.
  - Feld `_admins : AdminHistory?`, aktualisiert bei Anmeldung und im Sync-Pfad (Schlüsselwechsel-Erkennung um Zeile 600: Log mitlesen, prüfen, merken).
  - `BootstrapAsync`: Material mit `AddSigningKey`, Log-Eintrag 1, Glied 1 (`KeyChain.Create` mit Roster aus Eintrag 1), eigene Bestätigung.
  - `ChangePasswordAsync`: schreibt zusätzlich `signing_private`.
  - `UnlockOfflineAsync`: Material mit oder ohne Signaturschlüssel funktioniert.
  - `public bool IsConfirmedAdmin`, `public string? OwnFingerprint`.

- [ ] **Step 1: Failing scenarios** (in `ServerScenarios`, in beiden Testklassen registrieren):
  - `Setup_Creates_Admin_Log_And_Signed_Chain`: nach Bootstrap hat das Admin-Konto `IsConfirmedAdmin`, `OwnFingerprint` nicht leer; zweiter Rechner (neues Profil-Verzeichnis) meldet sich ohne Fehler an.
  - `Schema4_Database_Gets_Admin_Log_On_First_Admin_Login`: nach Einrichtung als Setup-Konto `admin_log`, `key_chain` leeren und `key_proof`, `key_proof_by`, `signing_key`, `signing_private` auf NULL setzen (Zustand wie nach Migration aus Schema 4); lokalen Vertrauensstand vergessen (`ForgetTeamKey`); Admin meldet sich an → Log hat 1 Eintrag, alle Benutzer haben Bestätigungen; zweiter Admin ist `ConfirmedAdmin == false`.
  - `Tampered_Admin_Log_Is_Rejected`: Setup-Konto fügt Eintrag mit gefälschter Signatur an → Anmeldung wirft `TeamKeyChangedException`.
  - Bestehende Szenarien `Key_Chain_And_Key_Proofs_Stop_Substituted_Keys` und `Removed_User_Delivered_By_Server_Blocks_Rotation` an das neue Modell anpassen.
- [ ] **Step 2:** `$env:ITDESK_TEST_PG="1"; dotnet test tests/ITDesk.Core.Tests --filter "FullyQualifiedName~Pg"` → neue Szenarien FAIL.
- [ ] **Step 3:** Implementieren.
- [ ] **Step 4:** Gleicher Befehl → PASS; gesamte Unit-Tests grün.

### Task 6: Signierende Admin-Aktionen

**Files:**
- Modify: `src/ITDesk.Data.Server/ServerDataSource.cs`, `src/ITDesk.Data.Server/ServerModels.cs`
- Test: `tests/ITDesk.Core.Tests/ServerScenarios.cs`

**Interfaces:**
- Consumes: Task 5 (`_admins`, `IsConfirmedAdmin`).
- Produces:
  - `ServerUser` bekommt `string? Fingerprint` und `bool ConfirmedAdmin` (Fingerabdruck nur für Rolle Admin gefüllt).
  - `private void RequireSignedAdmin()` – `RequireAdmin()` plus `IsConfirmedAdmin`, sonst `DataSourceException("Du bist als Administrator noch nicht bestätigt. Nenne einem bestätigten Administrator deinen Fingerabdruck (Passwort ändern → Mein Konto), damit er dich bestätigt.")`.
  - `CreateUserAsync`, `ResetUserPasswordAsync`, `SetUserRoleAsync`, `RemoveUserAsync`, `RotateKeyAsync`, neues `ConfirmAdminAsync` verlangen `RequireSignedAdmin`; alle Log-schreibenden laufen in `Mode.Exclusive`, lesen dort Log neu und prüfen es gegen `_admins.Head`.
  - Hilfsmethode `AppendAdminAsync(conn, tx, AdminRoster current, AdminAction, string login, byte[]? key, ct) : AdminRoster` und `ResignProofsAsync(conn, tx, string formerAdmin, ct)` (alle Zeilen mit `key_proof_by = formerAdmin` neu signieren, `key_proof_by = Login`).
  - `CreateUserAsync`: Bestätigung per `UserKeyProof.Sign`, kein Log-Eintrag, auch bei Rolle Admin.
  - `ResetUserPasswordAsync`: neue Bestätigung, `signing_key`/`signing_private` NULL; war Ziel im Log → `Remove` + `ResignProofsAsync`.
  - `SetUserRoleAsync`: Herabstufen eines Log-Admins → `Remove` + `ResignProofsAsync`. Befördern ändert nur die DB-Rolle.
  - `public Task ConfirmAdminAsync(string login, string fingerprint, CancellationToken ct = default)` – Ziel hat Rolle Admin, `signing_key` gesetzt, gültige Bestätigung, ist nicht im Log, `SigningFingerprint.Matches(fingerprint, signing_key)`; sonst verständliche `DataSourceException`. Dann `Add`.
  - `RotateKeyAsync(removeLogin)`: Entfernen eines Log-Admins → `Remove` + `ResignProofsAsync` vor dem Neuverpacken; Bestätigung via `UserKeyProof.Check(roster nach den Anhängen, …)`; Bestätigungen werden beim Wechsel **nicht** neu signiert; neues Glied mit `KeyChain.Create(generation, next, roster, Login, _userKey)`. Vorgänger-Glied fehlt bei vorhandener Kette → `TeamKeyChangedException` wie bisher.
  - Nach jeder Aktion `_admins` und `AdminHead` aktualisieren.

- [ ] **Step 1: Failing scenarios:**
  - `Removed_User_Cannot_Smuggle_Key_With_Old_Proof`: bert (User) wird entfernt; Setup-Konto fügt Zeile `mallory` mit berts altem öffentlichen Schlüssel und berts alter Bestätigung ein → nächster `RotateKeyAsync` wirft „nicht bestätigt“; mit von bert selbst signierter Bestätigung ebenso.
  - `Promotion_Needs_Fingerprint_And_Causes_No_False_Alarm`: carol wird Admin per `SetUserRoleAsync`; carol meldet sich an (erzeugt Schlüssel), ist unbestätigt und `CreateUserAsync` wirft; `ConfirmAdminAsync` mit falschem Fingerabdruck wirft, mit richtigem gelingt; carol wechselt den Schlüssel; dritter Rechner (anna, war offline) meldet sich ohne Fehler an; anna stuft carol herab; carols Bestätigungen sind neu signiert, nächster Wechsel durch anna gelingt.
  - `Admin_Password_Reset_Drops_Confirmation`: anna setzt carol (Admin, bestätigt) zurück → carol unbestätigt, nach Anmeldung neuer Fingerabdruck, Bestätigung erneut möglich.
  - `Unconfirmed_Admin_Cannot_Sign`: alle signierenden Methoden werfen für unbestätigten Admin.
- [ ] **Step 2:** PG-Filter → FAIL.
- [ ] **Step 3:** Implementieren.
- [ ] **Step 4:** PASS; gesamte Unit-Tests grün.

### Task 7: Oberfläche

**Files:**
- Modify: `src/ITDesk.App/ViewModels/ServerDialogViewModels.cs` (`ServerUsersDialogViewModel`, `ServerUserRow`, `ChangePasswordDialogViewModel`), `src/ITDesk.App/Views/ServerUsersDialogView.axaml`, `src/ITDesk.App/Views/ChangePasswordDialogView.axaml`

**Interfaces:**
- Consumes: `ServerUser.Fingerprint`, `ServerUser.ConfirmedAdmin`, `ServerDataSource.ConfirmAdminAsync`, `IsConfirmedAdmin`, `OwnFingerprint`.
- Produces:
  - `ServerUserRow`: Anzeige Fingerabdruck (bei Admins), Hinweis „noch nicht bestätigt“, Befehl „Als Administrator bestätigen“ (sichtbar, wenn Zeile Admin + unbestätigt und eigenes Konto bestätigt) mit Eingabefeld für den genannten Fingerabdruck in der Zeile (kein neuer Dialog).
  - Nach Befördern: Notice „„x“ ist jetzt Administrator, muss aber noch bestätigt werden: Lass dir seinen Fingerabdruck nennen …“.
  - Kopfbereich des Benutzerdialogs: eigener Fingerabdruck und, falls unbestätigt, Hinweis mit Anleitung.
  - `ChangePasswordDialogView` (nicht erzwungen) bekommt Abschnitt „Mein Konto“ mit eigenem Fingerabdruck; der Dialog-Titel bleibt.

- [ ] **Step 1:** Implementieren.
- [ ] **Step 2:** `dotnet build src/ITDesk.App --artifacts-path artifacts\verify` → 0 Warnungen, 0 Fehler.

### Task 8: Dokumentation, Prüfung, AOT

**Files:**
- Modify: `docs/SERVER-SETUP.md`, `docs/SQLSERVER-SETUP.md`, `docs/FUNKTIONEN.md`

- [ ] **Step 1:** Doku: Abschnitt Grenzen neu (entfernte Administratoren und offline Rechner, Vertrauen beim ersten Mal, Übergang aus 0.1.0-beta.1), Ablauf „Administrator befördern“ mit Fingerabdruck, Hinweis zum Passwort-Reset von Administratoren.
- [ ] **Step 2:** Volle Tests: `dotnet test tests/ITDesk.Core.Tests` und `$env:ITDESK_TEST_PG="1"; dotnet test tests/ITDesk.Core.Tests` → alles grün (SQL-Server-Szenarien übersprungen, sofern Image fehlt).
- [ ] **Step 3:** AOT-Publish → Exit 0, keine eigenen IL-Warnungen.
- [ ] **Step 4:** Agent `checker` auf alle Änderungen; kritische und wichtige Befunde beheben, Rest dem Benutzer melden.
