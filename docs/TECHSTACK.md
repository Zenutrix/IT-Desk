# IT-Desk – Techstack & Architektur

> Status: Entwurf v0.3 · Stand 2026-12-03 · Leitlinie: **so schnell und ressourcenschonend wie möglich, aber nur mit ausgereiften Bausteinen** (Vergleich siehe [VERGLEICH-TECHSTACK.md](VERGLEICH-TECHSTACK.md))
> Ziel: Open-Source Remote-Connection-Manager (vergleichbar mit Devolutions RDM / Royal TS) für Windows, macOS und Linux – **native Desktop-Software**, schnell, offline-fähig, sicher.
>
> Änderung zu v0.1: Tauri/React (Web-UI im WebView) wurde verworfen. IT-Desk ist eine native, kompilierte Desktop-Anwendung ohne HTML/JavaScript-Oberfläche.

---

## 1. Entscheidung auf einen Blick

| Bereich | Wahl | Warum |
|---|---|---|
| Sprache | **C# / .NET 10 (LTS)** | Kompiliert, schnell, ausgereift. Gleiche Plattform wie RDM und Royal TS. Erstklassige Treiber für SQL Server, PostgreSQL und SQLite |
| UI-Framework | **Avalonia UI** (MVVM mit CommunityToolkit.Mvvm) | Native Desktop-App für Windows, macOS und Linux aus einer Codebasis. GPU-gerendert über Skia, kein Browser, kein HTML. Docking (Dock.Avalonia), TreeView, DataGrid, Fluent-Theme, Hell/Dunkel |
| RDP | **IronRDP** über die offiziellen **.NET-Bindings** (`Devolutions.IronRdp`) | Eingebettetes RDP in Tabs auf allen 3 Plattformen. Phase 1 zusätzlich: externer Start von `mstsc` / FreeRDP. Unter Windows optional das Microsoft-RDP-ActiveX (`MsRdpClient`) als Alternative |
| SSH / SFTP | **SSH.NET** + eigenes Terminal-Control (VT100/xterm-Parser + Avalonia-Rendering) | Native Terminal-Darstellung, Ed25519/RSA/ECDSA, Port-Forwarding, Jump-Hosts, SFTP |
| Web-Sitzungen | **WebView2 nur im Web-Tab** (Windows; sonst Standardbrowser) | Eine Web-Sitzung braucht zwangsläufig eine Browser-Engine; die App selbst bleibt nativ. Der .NET-Wrapper von Microsoft nutzt klassisches COM-Interop (nicht AOT-fähig), daher eigene COM-Anbindung über Funktionszeiger; aus dem NuGet-Paket wird nur `WebView2Loader.dll` verwendet |
| Lokale Datendatei | **`.itdesk` = SQLite** (Microsoft.Data.Sqlite); alle Inhalte auf Anwendungsebene verschlüsselt, Passwörter zusätzlich getrennt | Ein Format für Einzeldatei *und* Offline-Cache, transaktionssicher, keine Sonder-SQLite-Builds nötig |
| Server-Datenbanken | **PostgreSQL** (Npgsql), **Microsoft SQL Server** (Microsoft.Data.SqlClient, Contained Database mit eigenen DB-Benutzern; Windows-/AD-Anmeldung später) | Mehrbenutzerbetrieb, Rechte, Audit |
| Datenzugriff | **Dapper** (mit Dapper.AOT) + versionierte SQL-Migrationen je Datenbank, **kein EF Core** | Kein ORM-Overhead, voll Native-AOT-fähig, schnellste Abfragen |
| Kryptografie | **NSec/libsodium**: XChaCha20-Poly1305, Argon2id, X25519, Ed25519; **BouncyCastle**: ML-KEM-768, ML-DSA-65 (quantensichere Hybridverfahren) | Geprüfte Implementierungen, keine Eigenbau-Krypto. .NET-eigenes `MLKem`/`MLDsa` scheidet aus (unter macOS nicht verfügbar) |
| OS-Schlüsselspeicher | Windows DPAPI / Credential Manager, macOS Keychain, Linux Secret Service (libsecret) | Optionale Entsperrung ohne Master-Passwort-Eingabe |
| Installer/Updates | Windows: **MSI (WiX)** für GPO/Intune + **Velopack** für Setup & Auto-Update; macOS: signiertes, notarisiertes **.app/DMG**; Linux: **AppImage, .deb, .rpm** | Echte Installation, Dateiverknüpfung `.itdesk`, Startmenü, Deinstallation |
| Kompilierung | **Native AOT** (Maschinencode, keine JIT-Runtime, getrimmt), Avalonia mit Compiled Bindings, kein Reflection-Code | Kaltstart und RAM nahe an Rust/C++, kleinere Installation. Fallback für einzelne Bibliotheken: ReadyToRun |
| Build/CI | GitHub Actions (Matrix Win/Mac/Linux), Code-Signing, `dotnet list package --vulnerable`, SBOM | Reproduzierbare, signierte Releases |
| Lizenz | **Apache-2.0** (kompatibel mit Avalonia/MIT, IronRDP, SSH.NET) | Firmeneinsatz unproblematisch |

### Warum diese Wahl?

- **.NET + Avalonia** ist die einzige Kombination, die *gleichzeitig* native Cross-Platform-UI, erstklassigen SQL-Server-Support (inkl. integrierter Windows-Authentifizierung wie bei RDM) und fertige IronRDP-Bindings bietet.
- **Alternativen, die verworfen wurden:**
  - *Tauri / Electron* – Oberfläche ist eine Webseite im WebView. Nicht gewünscht.
  - *Rust + Slint / iced* – sehr schnell, aber SQL-Server-Treiber und Terminal-Controls sind deutlich unreifer; mehr Eigenbau.
  - *Qt 6 / C++* – nativ und schnell, aber höherer Entwicklungsaufwand und Speichersicherheits-Risiken im Krypto- und Protokollcode.
  - *Pro Plattform eigene UI* (WPF/WinUI + AppKit + GTK) – echte OS-Steuerelemente, aber dreifacher UI-Aufwand.

> Hinweis zu „nativ“: Avalonia zeichnet seine Steuerelemente selbst (wie Flutter oder die JetBrains-IDEs), statt Win32/AppKit-Controls zu verwenden. Es ist eine kompilierte Desktop-Anwendung ohne Web-Technik; Fenster, Menüs (macOS-Menüleiste), Tray, Drag & Drop und Dateidialoge sind native Systemfunktionen.

---

## 2. Architektur

```
┌──────────────────────────────────────────────────────────────────┐
│  ITDesk.App  (Avalonia, MVVM)                                    │
│  Ordnerbaum · Tabs/Docking · Suche · Sitzungseditor · Benutzer   │
└───────────────▲──────────────────────────────────────────────────┘
                │ ViewModels / Services (Dependency Injection)
┌───────────────┴──────────────────────────────────────────────────┐
│  ITDesk.Core                                                     │
│  ┌────────────┐ ┌─────────────┐ ┌───────────────┐ ┌───────────┐  │
│  │ Vault/     │ │ Sync-Engine │ │ Protokolle    │ │ Audit-Log │  │
│  │ Crypto     │ │ Outbox,     │ │ IConnection-  │ │           │  │
│  │            │ │ Konflikte   │ │ Provider      │ │           │  │
│  └─────▲──────┘ └──────▲──────┘ │ RDP · SSH · Web│ └───────────┘  │
│        │               │        └───────────────┘                │
│  ┌─────┴───────────────┴────────────────────────────────────┐    │
│  │ IDataSource                                               │    │
│  │  ├─ LocalFileDataSource   (.itdesk, SQLite verschlüsselt) │    │
│  │  └─ ServerDataSource      (Cache, Sync, E2E) + Backend:   │    │
│  │       PgBackend (Npgsql) · SqlBackend (SqlClient)         │    │
│  └───────────────────────────────────────────────────────────┘    │
│  Offline-Cache = verschlüsselte lokale SQLite-DB pro Datenquelle  │
└──────────────────────────────────────────────────────────────────┘
```

### Solution-Struktur

```
IT-Desk/
├─ ITDesk.sln
├─ src/
│  ├─ ITDesk.App/                 Avalonia-Anwendung (Views, ViewModels)
│  ├─ ITDesk.Core/                Domänenmodell, Interfaces, Sync-Engine
│  ├─ ITDesk.Crypto/              Vault, Argon2id, Envelope-Encryption
│  ├─ ITDesk.Data.Sqlite/         .itdesk-Datei + Offline-Cache
│  ├─ ITDesk.Data.Server/         Server-Datenquelle: lokale Kopie, Sync, E2E (datenbankneutral)
│  ├─ ITDesk.Data.PostgreSql/     PostgreSQL
│  ├─ ITDesk.Data.SqlServer/      SQL Server
│  ├─ ITDesk.Protocols.Rdp/       IronRDP / mstsc / FreeRDP
│  ├─ ITDesk.Protocols.Ssh/       SSH.NET-Sitzung, Known-Hosts (TOFU), externer Start
│  ├─ ITDesk.Terminal/            VT100/xterm-Emulator, Tastatur-/Maus-Kodierung (ohne UI)
│  ├─ ITDesk.Protocols.Console/   Telnet, Seriell (System.IO.Ports), Pseudokonsole (ConPTY)
│  ├─ ITDesk.Protocols.Ftp/       FTP/FTPS-Client für den Dateibrowser
│  ├─ ITDesk.Protocols.Remote/    externe Starter (VNC, TeamViewer, AnyDesk, PowerShell, Datenbank, VPN …)
│  └─ ITDesk.Protocols.Web/       WebView2 (eigene COM-Anbindung, AOT-tauglich), Standardbrowser
├─ tests/                         xUnit-Tests je Projekt
├─ installer/                     WiX (MSI), Velopack, macOS/Linux-Packaging
├─ assets/branding/               Logo-Paket 03 (Signet, Wortmarke, App-Icons, ICO) – Farben: Navy #142F50, Blau #247BCC
└─ docs/
```

---

## 3. Datenmodell (Kern)

| Tabelle | Inhalt |
|---|---|
| `folders` | `id (UUIDv7)`, `parent_id`, `name`, `icon`, `sort`, `version`, `updated_at`, `deleted` |
| `sessions` | `id`, `folder_id`, `type` (`rdp`/`ssh`/`web`/…), `name`, `host`, `port`, `settings_json`, `credential_id`, `version`, … |
| `credentials` | `id`, `name`, `username`, **`secret_ciphertext`**, `nonce`, `key_id` – Passwörter/Keys **nur verschlüsselt** |
| `users` | App-Benutzer, `public_key (X25519)`, `role`, Status |
| `vault_keys` | pro Benutzer verschlüsselter Vault-Schlüssel (`wrapped_key`) |
| `permissions` | Ordner-ACL: Benutzer/Gruppe → lesen / verbinden / bearbeiten / Passwort anzeigen |
| `audit_log` | Wer hat wann was geöffnet/geändert/Passwort angezeigt (append-only) |
| `change_log` | Server-seitige fortlaufende Revisionsnummer für den Delta-Sync |

`settings_json` hält protokollspezifische Optionen (Auflösung, Gateway, Jump-Host, Start-URL …) → neue Protokolle (VNC, Telnet, SFTP, PowerShell-Remoting …) ohne Schema-Änderung erweiterbar. Jedes Protokoll implementiert `IConnectionProvider` (Einstellungs-Editor + Verbindungs-View).

---

## 4. Sicherheit

**Grundsatz: Zero-Knowledge gegenüber der Datenbank.** Wer Zugriff auf PostgreSQL/SQL Server oder die `.itdesk`-Datei hat (DBA, Backup, Angreifer), sieht keine Passwörter.

1. **Envelope-Encryption**
   - Jede Datenquelle hat einen zufälligen 256-bit *Vault-Key*.
   - Inhalte werden clientseitig mit **XChaCha20-Poly1305** unter dem Vault-Key verschlüsselt (auf jeder CPU gleich, 192-bit-Zufallsnonce); Zweck + Datensatz-ID sind Associated Data (verhindert Vertauschen von Ciphertexten).
   - `.itdesk` (umgesetzt): Vault-Key mit einem per **Argon2id** (m=64 MiB, t=3, p=1 – libsodium) aus dem Master-Passwort abgeleiteten Schlüssel verpackt.
   - Server-Datenquellen (PostgreSQL und SQL Server umgesetzt): Vault-Key pro Benutzer mit dessen **X25519-Public-Key** verpackt (ephemeres X25519 + HKDF-SHA256 + XChaCha20-Poly1305, gebunden an beide Public Keys und den Login); der Private-Key des Benutzers ist per Argon2id aus seinem Passwort geschützt (dasselbe Passwort wie der DB-Login; PostgreSQL bekommt es nur als SCRAM-Hash, SQL Server speichert es als eigenen Hash des Contained-Users).
   - **Quantensicher (hybrid, Schema-Stand PostgreSQL 6 / SQL Server 5):** Schutz gegen „jetzt speichern, später entschlüsseln“.
     Sicher, solange eines der beiden Verfahren hält.
     - Team-Schlüssel pro Benutzer: **X25519 + ML-KEM-768** (FIPS 203). Beide Geheimnisse gehen zusammen mit X25519-Chiffretext,
       X25519-Empfänger, SHA-256 von ML-KEM-Chiffretext und -Empfänger und dem Login in **HKDF-SHA256** (ähnlich X-Wing), dann
       XChaCha20-Poly1305. Format 2: `0x02 ‖ X25519-ephemer (32) ‖ ML-KEM-Chiffretext (1088) ‖ Nonce (24) ‖ Ciphertext + Tag (48)`
       = 1193 Byte. Format 1 (klassisch, 104 Byte) wird nur noch gelesen und für Konten vor dem Umstieg erzeugt.
     - Signaturen (Administrator-Log, Schlüsselkette, Bestätigungen): **Ed25519 + ML-DSA-65** (FIPS 204), gültig nur, wenn beide
       stimmen. Schlüssel `0x02 ‖ Ed25519 (32) ‖ ML-DSA (1952)`, Signatur `0x02 ‖ Ed25519 (64) ‖ ML-DSA (3309)`; beide Teile
       unterschreiben `„itdesk-hybrid-sig:v1“ ‖ SHA-256(Schlüssel) ‖ Nachricht`, damit der Ed25519-Teil allein nie als klassische
       Signatur durchgeht. Welches Format gilt, bestimmt der Schlüssel im Administrator-Log.
     - Private ML-KEM-/ML-DSA-Schlüssel werden als Seed (64 bzw. 32 Byte) mit derselben Argon2id-Ableitung verpackt wie X25519
       (eigene Associated Data je Teil). Beim Entsperren wird jeder öffentliche Schlüssel aus dem privaten neu abgeleitet und verglichen.
       Anders als die libsodium-Schlüssel liegen sie während der Sitzung im verwalteten Speicher.
     - Symmetrisch bleibt es bei XChaCha20-Poly1305 (256 Bit) und Argon2id; dagegen hilft ein Quantenrechner nur quadratisch (Grover).
   - **Umstieg** (wie beim Signaturschlüssel):
     1. Jeder Benutzer bekommt bei der nächsten Anmeldung mit Passwort ML-KEM-768 und einen hybriden Signaturschlüssel. Der Ed25519-Teil
        bleibt der bisherige Schlüssel, X25519 bleibt unverändert. Seinen ML-KEM-Schlüssel bestätigt er mit einem HMAC über einen aus
        dem Team-Schlüssel abgeleiteten Schlüssel (`users.kem_attest`). So kann der Datenbankbetreiber keinen eigenen unterschieben.
     2. Ein bestätigter Administrator trägt bei seiner Anmeldung seinen Wechsel ins Log ein (Aktion `rekey`, mit dem bisherigen
        Schlüssel unterschrieben) und erneuert seine Bestätigungen. Dann bestätigt er die ML-KEM-Schlüssel der Benutzer
        (Bestätigung v3 über X25519 und ML-KEM) und verpackt deren Team-Schlüssel hybrid neu.
     3. Haben alle Benutzer quantensichere Schlüssel, wechselt IT-Desk einmal automatisch den Team-Schlüssel. Die neue Generation ist
        nur hybrid verpackt und in der Schlüsselkette mit dem signierten Merkmal „nur noch hybrid“ markiert.
     4. Neue Benutzer, zurückgesetzte Passwörter und neue Datenquellen sind von Anfang an hybrid.
   - **Downgrade-Schutz:**
     - Das Merkmal „nur noch hybrid“ ist mit unterschrieben und darf in späteren Generationen nicht fehlen.
     - Ab dann lehnen Clients klassisch verpackte Team-Schlüssel ab, und Administratoren verpacken nicht mehr klassisch.
     - Sobald ein hybrider Schlüssel im Log steht, nimmt das Log keine klassischen Schlüssel mehr auf, und ein Wechsel zurück ist unmöglich.
     - Eine klassische Bestätigung gilt nie für ein Konto mit ML-KEM-Schlüssel.
     - Ein Rechner, der den ML-KEM-Schlüssel seines Kontos kennt, verbindet sich nicht mehr, wenn er in der Datenbank fehlt.
     - Ältere IT-Desk-Versionen sperrt der Schema-Stand aus. Sie öffnen nur noch ihre lokale Kopie, nur lesend.
   - **Grenzen:**
     - Datenbank-Sicherungen aus der Zeit vor dem automatischen Schlüsselwechsel enthalten den Team-Schlüssel nur klassisch verpackt.
       Wer eine solche Sicherung hat und später X25519 brechen kann, liest alles, was bis dahin gespeichert war.
     - Bis zum Abschluss des Umstiegs könnte ein aktiver Angreifer mit Schreibzugriff auf die Datenbank ein noch nicht umgestelltes
       Konto auf klassisch halten.
     - Release-Manifeste (Updates) sind weiter nur mit Ed25519 signiert.
   - Benutzer anlegen = Admin verpackt den Vault-Key für die neuen Public-Keys. Benutzer entfernen = **Key-Rotation** (neuer Vault-Key, Re-Encrypt).
2. **`.itdesk`-Datei** (umgesetzt, Format `itdesk/1`): SQLite mit `application_id` „ITDS“. Im Klartext stehen nur IDs, Ordnerstruktur (Eltern-IDs), Versionen und Zeitstempel. Namen, Hosts, Benutzer, Notizen usw. liegen verschlüsselt in `data`, Passwörter getrennt in `secret` und werden erst bei Bedarf entschlüsselt. Löschen = Tombstone (`deleted`), `secure_delete` an. Geplant: Schlüsseldatei / Windows Hello / Touch ID als zweiter Faktor.
3. **Datenbankverbindung**: TLS erzwungen (Zertifikatsprüfung, optional Pinning). DB-Zugangsdaten im OS-Schlüsselspeicher, nie im Klartext in Config-Dateien.
4. **Rechte serverseitig** (umgesetzt für beide: Rollen Nur lesen / Bearbeiten / Administrator und Ordner-ACL ✅ – Ordner samt Inhalt nur für ausgewählte Benutzer, wahlweise nur lesend, vererbt im Baum): PostgreSQL **Row-Level-Security**, SQL Server **Security Policy** (RLS) + Stored Procedures (`EXECUTE AS OWNER`) + eigene DB-Rollen. Damit greift die ACL auch, wenn jemand die DB direkt abfragt.
5. **Benutzerverwaltung wie RDM**: Ein Einrichtungs-Assistent legt Schema, Rollen (`itd_<db>_admin`, `itd_<db>_user`, `itd_<db>_readonly`) und den ersten Administrator an, weitere Benutzer über geprüfte `SECURITY DEFINER`-Funktionen (Admins brauchen kein `CREATEROLE`) – Anleitungen in [SERVER-SETUP.md](SERVER-SETUP.md) und [SQLSERVER-SETUP.md](SQLSERVER-SETUP.md); bei SQL Server später optional **Windows-Authentifizierung / AD-Gruppen** (Entwurf in [SQLSERVER-SETUP.md](SQLSERVER-SETUP.md#windows-anmeldung-und-ad-gruppen): Schlüsselpasswort statt DB-Passwort, Freigabe durch einen Admin).
   **Ordner-ACL und Verschlüsselung (Entscheidung):** ein Team-Schlüssel pro Datenquelle, die ACL setzt der Server durch (RLS bzw. Security Policy). Eigene Schlüssel pro verborgenem Ordner würden bei jeder ACL-Änderung Neuverschlüsselung und Schlüsselverteilung brauchen, offline gemachte Änderungen verkomplizieren und gegen Benutzer, die ohnehin schon alles gesehen haben, wenig bringen. Wer kryptografische Trennung braucht, legt eine eigene Datenquelle an. Ordner-IDs und Eltern-IDs bleiben Klartext (nötig für die serverseitige Vererbung).
6. **Im Speicher**: Secrets nur kurzlebig in gepinnten Byte-Arrays, nach Gebrauch überschrieben (`CryptographicOperations.ZeroMemory`); Auto-Lock nach Inaktivität; Zwischenablage wird nach 30 s geleert.
7. **Audit**: Server-Trigger protokollieren jede Änderung (wer, wann, was, Version) in `itdesk.audit`; Ansicht **Extras → Protokoll** für Administratoren mit Filter und Seiten ✅. Geplant: Hash-Kette (jede Zeile enthält den Hash der vorherigen) → Manipulation erkennbar.
8. **Supply Chain**: Paket-Schwachstellenprüfung in CI, Central Package Management mit festen Versionen, signierte Releases, SBOM.

---

## 5. Offline-Modus & Synchronisation

- Jede Server-Datenquelle hat einen **lokalen verschlüsselten Cache** im Benutzerprofil.
- Lesen läuft **immer gegen den lokalen Cache** → UI ist sofort schnell, auch bei langsamer DB.
- **Pull**: Server liefert Änderungen seit der letzten bekannten Revisionsnummer (`change_log`). Hintergrund-Polling (z. B. 30 s), bei PostgreSQL zusätzlich `LISTEN/NOTIFY`, bei SQL Server optional Query Notifications.
- **Push**: lokale Änderungen landen in einer **Outbox**-Tabelle und werden übertragen, sobald die Verbindung wieder da ist.
- **Konflikte**: optimistisches Locking über `version`. Feld-für-Feld-Merge; nur wenn dasselbe Feld beidseitig geändert wurde, Dialog „meine / Server / zusammenführen“.
- Offline-Verfügbarkeit **pro Ordner/Datenquelle durch Admin steuerbar** (z. B. „Passwörter nicht offline cachen“), mit Ablaufzeit für den Cache.
- Löschungen als Tombstones (`deleted = true`), damit sie sauber synchronisiert werden.

---

## 6. Plattformen & Installation

| Plattform | Paket | Besonderheiten |
|---|---|---|
| Windows 10/11 (x64, ARM64) | **MSI** (WiX) + Velopack-Setup | Startmenü, `.itdesk`-Verknüpfung, Auto-Update, Code-Signing |
| macOS 12+ (Intel + Apple Silicon) | **.app im DMG**, signiert & notarisiert | Native Menüleiste, Keychain, Touch ID |
| Linux (x64, ARM64) | **AppImage**, `.deb`, `.rpm` | Secret Service (GNOME Keyring/KWallet) |

Erster Start: Assistent „Neue `.itdesk`-Datei anlegen“ oder „Mit PostgreSQL / SQL Server verbinden“ (inkl. Schema-Anlage & Admin-Benutzer).

---

## 7. Roadmap

Aktueller Stand und Planung: [ROADMAP.md](ROADMAP.md). Die Phasen unten sind die ursprüngliche Einteilung.

| Phase | Inhalt |
|---|---|
| **0 – Fundament** | Solution-Struktur, Avalonia-Gerüst, CI, `.itdesk`-Datei, Vault/Crypto, Ordnerbaum + Sitzungs-CRUD |
| **1 – MVP** | SSH (eingebettetes Terminal in Tabs ✅), Web (eingebettet), RDP extern (mstsc / FreeRDP) ✅, Suche ✅ |
| **2 – Team** | PostgreSQL + SQL Server ✅, Benutzer/Rollen ✅, Ordner-ACL ✅, Offline-Cache + Sync ✅, Audit-Log mit Ansicht ✅, Schema-Versionierung mit serverseitiger Sperre alter Clients ✅ ([UPDATES.md](UPDATES.md)); offen: Windows-/AD-Anmeldung für SQL Server, Hash-Kette im Audit |
| **3 – RDP eingebettet** | IronRDP in Tabs ✅ (NLA/TLS, Zertifikatsprüfung, dynamische Größe, Text-Zwischenablage unter Windows ✅), RD-Gateway, Multi-Monitor, Laufwerk-Umleitung – offene Punkte in [SITZUNGSTYPEN.md](SITZUNGSTYPEN.md) |
| **4 – Erweiterungen** | VNC, SFTP-Browser, Telnet, PowerShell/WinRM, Passwort-Generator, Plugin-API |

---

## 8. Nächste Schritte

1. ~~.NET 10 SDK installieren~~ ✅ (10.0.404 + VS Build Tools für Native AOT)
2. ~~Git-Repo, Solution-Struktur, Avalonia-App mit Branding, AOT-Prüfung aller Treiber~~ ✅. Ergebnisse siehe [MESSUNGEN.md](MESSUNGEN.md).
   **Performance-Budget** (Native AOT): Kaltstart < 0,5 s ✅ (~0,1–0,3 s) · RAM im Leerlauf < 80 MB ✅ mit Software-Rendering (47 MB), ❌ mit GPU-Rendering (143 MB, davon ~95 MB GPU-Treiber) · Installation < 40 MB: aktuell 37,6 MB ohne Treiber, mit Treibern ~55–60 MB → Budget auf **< 60 MB unkomprimiert** angepasst. ~~Budget-Messung als CI-Schritt einrichten.~~ ✅ Job „Performance-Budget (AOT)“ in `ci.yml` ([RELEASES.md](RELEASES.md#performance-budget-in-der-ci)). **Stand 2026-12-04:** 81 MiB (siehe [MESSUNGEN.md](MESSUNGEN.md)) → CI-Grenze vorerst auf **< 85 MiB** angehoben. **Stand 2026-12-09:** Grenzen auf **< 120 MiB** Installation und **< 100 MiB** RAM im Leerlauf angehoben; Größe ist zweitrangig, an der Qualität wird nicht gespart.
3. `ITDesk.Crypto` + `.itdesk`-Dateiformat inkl. Tests.
4. ~~UI-Grundgerüst: Ordnerbaum, Tabs, Sitzungseditor~~ ✅
5. ~~Eingebettetes SSH-Terminal in Tabs~~ ✅ – eigener Emulator (`ITDesk.Terminal`), Rendering per GlyphRun im festen Raster, Host-Key-Prüfung (TOFU, Warnung bei Änderung), Passwort/keyboard-interactive/Standardschlüssel aus `~/.ssh`.
   Inzwischen ✅: Schlüsselbibliothek und Schlüsseldateien pro Sitzung (Passphrase, Ed25519/ECDSA/RSA), SSH-Agent (OpenSSH-Agent/Pageant, `SSH_AUTH_SOCK`), Jump-Host-Ketten (ProxyJump über lokale Tunnel), Port-Weiterleitungen (lokal/entfernt/SOCKS, Status im Tab), SFTP-Dateibrowser, Terminal-Einstellungen (Schrift, Farbschemata hell/dunkel, Cursor, Verlauf, Glocke – global und pro Sitzung), Syntax-Hervorhebung (Regelsets pro Sitzung und Ordner).
   Offen: Agent-Weiterleitung (SSH.NET hat dafür keine öffentliche API), Jump-Hosts/Weiterleitungen beim externen Terminal; Details in [SITZUNGSTYPEN.md](SITZUNGSTYPEN.md).
6. ~~Navigation & Sitzungseditor überarbeiten~~ ✅ – wählbare Symbole und Farben für Ordner und Sitzungen (Standard immer zuerst), Online-/Offline-Anzeige der Datenquelle, neuer Editor mit Live-Vorschau.
7. ~~Update- und Datenbank-Versionierung nach [UPDATES.md](UPDATES.md).~~ ✅ Signiertes Manifest, Velopack-Installer für Windows (pro Benutzer, Delta, Rückfall), `JsonExtensionData`, Versionssperre für Team-Datenbanken mit Update-Aufforderung.
   Offen: Velopack für Linux/macOS, MSI, Authenticode-Signatur, Offline-Kopie nur lesend bei zu alter Version.
