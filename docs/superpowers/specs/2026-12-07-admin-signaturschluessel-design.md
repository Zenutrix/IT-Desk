# Administrator-Signaturschlüssel – Design

Stand: 7. Dezember 2026. Status: zur Freigabe.

## Warum

Server-Datenquellen schützen sich heute gegen einen böswilligen Datenbankbetreiber mit zwei Mechanismen aus der laufenden
Härtung (noch nicht committet, nicht veröffentlicht):

- `users.key_proof`: Der öffentliche X25519-Schlüssel eines Benutzers ist mit dem Team-Schlüssel „bestätigt“
  (`TeamCrypto.ProvePublicKey`). Beim Schlüsselwechsel bekommen nur bestätigte Schlüssel den neuen Team-Schlüssel.
- `itdesk.key_chain`: Jede Generation des Team-Schlüssels wird von der vorherigen signiert. Deren Signaturschlüssel liegt mit
  dem Team-Schlüssel der Generation verschlossen (`KeyChain`).

Beides hängt am Team-Schlüssel. Ein **entfernter Benutzer** kennt den alten Team-Schlüssel. Zusammen mit dem
Datenbankbetreiber kann er

1. eine Fantasie-Zeile mit eigenem öffentlichem Schlüssel und gefälschter Bestätigung einschleusen; beim nächsten Wechsel
   bekommt sie den neuen Team-Schlüssel, und
2. ein Kettenglied für einen eigenen Team-Schlüssel fälschen, das Rechner übernehmen, die beim Wechsel offline waren.

Ziel: Nur **Administratoren** können Benutzerschlüssel bestätigen und Kettenglieder anlegen, und zwar mit einem persönlichen
Schlüssel, den nur sie selbst kennen. Den Team-Schlüssel zu kennen, reicht dafür nicht mehr.

## Ziele

- Ein entfernter normaler Benutzer kann auch zusammen mit dem Datenbankbetreiber weder Schlüssel einschleusen noch
  Kettenglieder fälschen.
- Ein entfernter oder herabgestufter Administrator kann das nicht mehr gegenüber Rechnern, die seine Entfernung schon
  gesehen haben.
- Kein Administrator kennt den Signaturschlüssel eines anderen, auch nicht, wer das Konto angelegt oder das Passwort
  zurückgesetzt hat.
- Kein zusätzlicher Schritt für neue normale Benutzer (Vertrauensanker bei der ersten Anmeldung, „Variante 1“).
  Einziger manueller Schritt: Fingerabdruck-Vergleich beim Befördern zum Administrator.
- Läuft auf PostgreSQL und SQL Server, AOT-kompatibel, ohne neue Pakete (NSec bringt Ed25519 mit).

## Nicht-Ziele

- Schutz vor einem Betreiber, der **vor der ersten Anmeldung** eines Rechners manipuliert (Vertrauen bei erster Anmeldung).
- Schutz vor einem entfernten Administrator gegenüber Rechnern, die seit seiner Entfernung offline waren. Das ginge nur mit
  einem ständig erreichbaren, unabhängigen Dienst.
- Fingerabdruck-Eingabe für normale Benutzer bei der ersten Anmeldung (Variante 2, abgewählt).

## Anti-Ziele

- Fehlalarme: Ein legitimer Wechsel, eine Beförderung oder ein entfernter Administrator darf auf keinem Rechner
  „Team-Schlüssel geändert“ auslösen.
- Aussperren: Kein Ablauf darf dazu führen, dass niemand mehr gültig signieren kann (letzter Administrator bleibt).
- Stille Automatik: Kein Client nimmt jemanden ohne ausdrückliche Bestätigung eines Administrators in die
  Administratorliste auf, auch nicht, weil `users.role` auf `admin` steht.

## Ansätze

| Ansatz | Was er bringt | Warum (nicht) |
|---|---|---|
| **A: Persönliche Admin-Schlüssel + signierte Administratorliste** (gewählt) | schließt beide Lücken für normale Benutzer; Grenze nur bei entfernten Admins und offline Rechnern | eigener Mechanismus, Schema-Änderung |
| B: Lokale Empfängerliste am Admin-Rechner, unbekannte Schlüssel beim Wechsel nachfragen | kein Schema | schließt Lücke 2 (Kettenglieder) nicht, Nachfragen auf jedem Admin-Rechner |
| C: Wie A, aber jede Änderung der Administratoren auf jedem Rechner bestätigen lassen | kein Log nötig | ständige Rückfragen auf allen Rechnern |

Vertrauensanker: Variante 1 (vom Benutzer gewählt). Ein Rechner übernimmt bei der ersten Anmeldung die Administratorliste,
die der Server zeigt, und akzeptiert danach nur noch signierte Änderungen.

Herkunft des Signaturschlüssels: vom Benutzer selbst erzeugt, beim Befördern per Fingerabdruck bestätigt (vom Benutzer
gewählt). Verworfen: Ableitung aus dem X25519-Schlüssel, weil den der anlegende oder zurücksetzende Administrator erzeugt
und damit auch den Signaturschlüssel kennen würde.

## Entscheidungen

### 1. Signaturschlüssel

- Jeder Benutzer erzeugt **auf seinem eigenen Rechner** einen zufälligen Ed25519-Schlüssel, und zwar bei der ersten eigenen
  Anmeldung mit dieser Version, wenn seine Zeile noch keinen hat. Der private Teil liegt mit seinem Passwort geschützt in der
  Zeile (wie `private_key`), der öffentliche in `users.signing_key`.
- Passwort ändern verpackt ihn neu. Passwort zurücksetzen durch einen Administrator löscht ihn (der Benutzer erzeugt beim
  nächsten Anmelden einen neuen); war der Benutzer Administrator, siehe Abschnitt 3.
- Den eigenen Schlüssel setzen darf ein Benutzer nur, solange die Spalte leer ist (eigene Funktion/Prozedur in der Datenbank).
  Das schützt vor Versehen, nicht vor dem Betreiber. Gegen den hilft der Fingerabdruck-Vergleich.
- Fingerabdruck: kurze, gut vorlesbare Darstellung eines Hashwerts von `signing_key` (z. B. 4 Gruppen à 4 Zeichen).
  Jeder sieht seinen eigenen unter „Mein Konto“.

### 2. Administratorliste (`itdesk.admin_log`)

- Nur anhängendes Log: `seq` (fortlaufend ab 1), `action` (`add` oder `remove`), `login`, `signing_key` (bei `add`),
  `prev_hash` (SHA-256 des vorherigen Eintrags, beim ersten 32 Nullbytes), `signer` (Login), `signature`.
- Signiert wird `"itdesk-admins:v1" ‖ seq ‖ prev_hash ‖ action ‖ login ‖ signing_key`. Der Unterzeichner muss im Stand
  **vor** dem Eintrag Administrator sein. Eintrag 1 unterschreibt der einrichtende Administrator selbst.
- Der letzte Administrator kann nicht entfernt werden.
- Rechner merken sich `(seq, hash)` des zuletzt geprüften Eintrags in der lokalen Kopie (neben `chain_gen`/`chain_pub`, bleibt
  bei `Clear()` erhalten), prüfen bei jeder Anmeldung und jedem Sync das ganze Log ab Eintrag 1 und verlangen, dass der
  gemerkte Eintrag darin unverändert vorkommt. Ohne gemerkten Stand wird das Log übernommen, sofern es in sich stimmig ist.
- Wer **krypto-seitig** Administrator ist, bestimmt nur das Log. Die Datenbankrolle (`users.role`) regelt weiter die Rechte
  in der Datenbank. Ein Benutzer mit Rolle `admin`, der nicht im Log steht, ist „Administrator, noch nicht bestätigt“: Er
  kann nichts tun, was eine Signatur braucht (Benutzer anlegen, Passwort zurücksetzen, Rollen ändern, Schlüssel wechseln,
  Benutzer entfernen) und bekommt dafür eine verständliche Meldung.

### 3. Befördern, Herabstufen, Zurücksetzen

- **Befördern oder bestätigen** (`SetUserRoleAsync` auf Admin, ebenso „Als Administrator bestätigen“ für einen schon
  eingetragenen, aber unbestätigten Admin): Der Zielbenutzer braucht einen `signing_key` (sonst Meldung: „… muss sich erst
  einmal anmelden“). Der befördernde Administrator bekommt den Fingerabdruck angezeigt und bestätigt, dass er mit dem
  übereinstimmt, den ihm der Benutzer genannt hat. Dann wird `add` angehängt.
- `CreateUserAsync` mit Rolle Admin legt den Benutzer an; ins Log kommt er erst über die Bestätigung nach seiner ersten
  Anmeldung.
- **Herabstufen oder Entfernen** eines Administrators hängt `remove` an. In derselben Transaktion signiert der ausführende
  Administrator alle Bestätigungen (Abschnitt 4) neu, die der Betroffene unterschrieben hatte.
- **Passwort zurücksetzen** eines Administrators: `remove` anhängen, seine Bestätigungen neu signieren, `signing_key` löschen.
  Er ist danach „noch nicht bestätigt“, bis ihn jemand wie beim Befördern wieder bestätigt.
- `add` für einen Login, der schon im Log steht, ist nicht zulässig (erst `remove`).

### 4. Bestätigung der Benutzerschlüssel (`users.key_proof`)

- Statt der Team-Schlüssel-Verschlüsselung: Ed25519-Signatur eines Administrators über
  `"itdesk-userkey:v2" ‖ login (klein) ‖ public_key`. Neue Spalte `users.key_proof_by` (Login des Unterzeichners).
- Beim Schlüsselwechsel und beim Verpacken des Team-Schlüssels gilt eine Bestätigung nur, wenn ihr Unterzeichner im aktuell
  geprüften Log Administrator ist und die Signatur zu dessen dort eingetragenem Schlüssel passt.
- Der Signaturschlüssel des Benutzers ist bewusst nicht Teil der Bestätigung; gebunden wird er nur über den
  Fingerabdruck-Vergleich beim Befördern.

### 5. Schlüsselkette (`itdesk.key_chain`) neu

- Glied: `generation`, `commitment` (wie bisher), `admin_seq` (Stand des Logs beim Anlegen), `signer`, `signature` über
  `"itdesk-keychain:v2" ‖ generation ‖ commitment ‖ admin_seq`. Versiegelter Signaturschlüssel und `link` entfallen.
- Jedes Glied, auch das erste, signiert ein Administrator, der im Stand `admin_seq` im Log steht.
- Prüfung vom gemerkten Glied bis zur aktuellen Generation: lückenlos, Signaturen gültig, `admin_seq` nicht fallend, und jedes
  **neue** Glied hat `admin_seq ≥` dem **neuesten** Log-Stand, den der Rechner bisher geprüft und gemerkt hat. Damit kann
  sich ein entfernter oder herabgestufter Administrator nicht auf einen Stand vor seiner Entfernung zurückdatieren, sobald
  der Rechner die Entfernung gesehen hat.
- Damit das keine Fehlalarme erzeugt, werden Log-Einträge und Kettenglieder unter derselben exklusiven Sperre geschrieben
  (`LockVaultAsync`), und ein Glied nimmt immer den zu diesem Zeitpunkt neuesten Log-Stand.
- Legitime alte Glieder eines später entfernten Administrators bleiben gültig (geprüft gegen den Stand `admin_seq`).
- Das letzte Glied muss zum Team-Schlüssel passen (`commitment`).

### 6. Schema

- **Migration 5 wird ersetzt, nicht ergänzt.** Sie ist nicht veröffentlicht (veröffentlicht ist `v0.1.0-beta.1` mit Schema 4).
  Test-Datenbanken, auf denen die alte Migration 5 lief, melden danach eine abweichende Prüfsumme und müssen neu angelegt
  werden (Docker-Testserver).
- Migration 5 enthält: `admin_log`, neue `key_chain`, `users.signing_key`, die Spalte für den verpackten privaten
  Signaturschlüssel, `users.key_proof`, `users.key_proof_by` und die Ordnerbindung der SSH-Schlüssel wie bisher. Rechte und
  Row-Level-Security bzw. Security Policy analog zu `key_chain` heute: alle Rollen lesen, nur Administratoren fügen an; kein
  UPDATE oder DELETE auf `admin_log` und `key_chain`.
- Funktion/Prozedur für „eigenen Signaturschlüssel setzen, wenn leer“ und für das Neuverpacken beim Passwortwechsel.

### 7. Übergang für Datenbanken aus 0.1.0-beta.1

- Der erste Administrator, der sich mit der neuen Version anmeldet, legt in einer Transaktion an: seinen Signaturschlüssel,
  Log-Eintrag 1 (er selbst), das Glied der aktuellen Generation und Bestätigungen für alle vorhandenen Benutzer. Das
  entspricht dem heutigen `StartChainAsync` und ist Vertrauen beim ersten Mal.
- Alle anderen Datenbank-Administratoren sind danach „noch nicht bestätigt“ und werden wie beim Befördern per Fingerabdruck
  bestätigt. Keine automatische Aufnahme.

### 8. Oberfläche und Meldungen

- „Mein Konto“: eigener Fingerabdruck.
- Benutzerverwaltung: Fingerabdruck jedes Administrators, Status „noch nicht bestätigt“, Aktion „Als Administrator
  bestätigen“ mit Fingerabdruck-Vergleich. Beim Befördern derselbe Vergleich.
- Passt das Log nicht zum gemerkten Stand, gibt es dieselbe Behandlung wie heute bei `TeamKeyChangedException`, einschließlich
  „Vertrauen zurücksetzen“ (`ForgetTeamKey` vergisst dann auch den Log-Stand).

### 9. Tests

- Krypto-Unit-Tests:
  - gefälschte Bestätigung eines entfernten Benutzers abgelehnt;
  - gefälschtes Glied eines entfernten Benutzers abgelehnt;
  - rückdatiertes Glied eines entfernten oder herabgestuften Administrators abgelehnt, sobald der Rechner die Entfernung kennt;
  - legitimes altes Glied eines später entfernten Administrators akzeptiert;
  - Log mit verändertem, fehlendem oder umsortiertem Eintrag abgelehnt;
  - Eintrag eines Nicht-Administrators abgelehnt;
  - letzter Administrator nicht entfernbar.
- Server-Szenarien für beide Backends (`ServerScenarios.cs`):
  - Benutzer entfernen plus Fantasie-Zeile mit alter Bestätigung: Wechsel verweigert;
  - Befördern mit Fingerabdruck und Herabstufen ohne Fehlalarm auf einem zweiten Rechner;
  - unbestätigter Admin kann nicht signieren;
  - Passwort-Reset eines Administrators;
  - Übergang einer Schema-4-Datenbank.

### 10. Dokumentation

- `docs/SERVER-SETUP.md` und `docs/SQLSERVER-SETUP.md`: Abschnitt zu den Grenzen neu (entfernte Administratoren und offline
  Rechner, erstes Vertrauen) und Ablauf „Administrator befördern“ mit Fingerabdruck.
- `docs/FUNKTIONEN.md`: Fingerabdruck und Bestätigung kurz erwähnen.

## Dem Umsetzenden überlassen

- Genaue Fehlertexte, Name einer eventuellen neuen Ausnahme, Spaltentypen im SQL-Server-Dialekt.
- Ob der private Signaturschlüssel mit derselben Argon2-Ableitung wie `private_key` geschützt wird (bevorzugt, damit das
  Entsperren nicht doppelt so lange dauert) oder eigenständig.
- Ob `KeyChain` umgebaut oder durch eine neue Klasse ersetzt wird; alte Tests werden entsprechend angepasst.
- Darstellung des Fingerabdrucks im Detail.
