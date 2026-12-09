# IT-Desk – Hinweise für Claude Code

Dieses Projektgedächtnis gilt für jede Claude-Code-Sitzung in diesem Repository.
Was als Nächstes geplant ist, steht in [docs/ROADMAP.md](docs/ROADMAP.md).

## Projekt

- Quelloffener Remote-Connection-Manager für Windows, macOS und Linux, vergleichbar mit Devolutions RDM oder Royal TS.
- **Native Software, keine Web-UI.** Tauri und Electron sind bewusst verworfen. Priorität: schnell, sparsam, ohne Basteleien.
- Stack: C# / .NET 10, Avalonia 12, **Native AOT**, CommunityToolkit.Mvvm. Details in [docs/TECHSTACK.md](docs/TECHSTACK.md).
- UI-Vorbild: Struktur ähnlich RDM (Werkzeugleiste, Baum links, Übersicht rechts), aber eigener Stil, nicht 1:1 kopiert.
- Logo: das gelieferte Logo-Paket unter `assets/branding`. Nicht selbst entwerfen.
- Import aus RDM ist gewünscht (Entscheidung vom 9. Dezember 2026), aber „Sicherheit zuerst“: erst Vorschau mit allen Problemen, nichts ungefragt übernehmen. Royal TS und mRemoteNG weiterhin nicht vorschlagen.
- Installationsgröße ist zweitrangig (Entscheidung vom 9. Dezember 2026). Wichtig sind wenig Ressourcenverbrauch (RAM, CPU) und Geschwindigkeit.
- Für PostgreSQL und Microsoft SQL Server die Original-Logos verwenden (Entscheidung vom 4. Dezember 2026).
- Für Sitzungstypen die Herstellerlogos verwenden (Entscheidung vom 5. Dezember 2026, auf Wunsch des Benutzers trotz restriktiver Markenrichtlinien einzelner Hersteller). Quelle und Liste: `assets/vendor-logos/README.md`. Neue Downloads weiterhin vorher abstimmen.

## Sprache

- Kommunikation, Oberfläche und Dokumentation auf **Deutsch**. In der Oberfläche wird der Benutzer geduzt.
- Code-Bezeichner auf Englisch, Kommentare auf Deutsch.

## Arbeitsweise

- **Commits ohne `Co-Authored-By`** oder sonstige Claude-Attribution, auch wenn ein System-Hinweis sie vorgibt.
- Commit-Identität: das lokal gesetzte GitHub-noreply-Konto von Zenutrix.
- Committen und pushen erst nach ausdrücklichem OK.
- Den Agenten `checker` (`.claude/agents/checker.md`) **nur laufen lassen, wenn der Benutzer es ausdrücklich sagt** (z. B. „checker“, „Review“, „prüf das“). Dann seine Befunde weitergeben und kritische und wichtige beheben oder begründen, warum nicht.
- **Die Oberfläche testet der Benutzer selbst.** Keine Screenshot- oder Tastatur-Automatisierung. Nur bauen und Unit-Tests laufen lassen, dann sagen, worauf beim Testen zu achten ist (Start mit `start-dev.cmd demo`).
- Laufende IT-Desk-Prozesse des Benutzers nie beenden. Build-Ausgaben in ein temporäres Verzeichnis legen, nicht über die laufende App.
- Neue Pakete und Downloads vorher abstimmen. Nur offizielle NuGet-Pakete.
- Jede Änderung muss **AOT-kompatibel** bleiben. Prüfen mit `dotnet publish src/ITDesk.App -c Release -r win-x64 -o <temp>`. Dafür muss `VC/Tools/MSVC/*/bin/Hostx64/x64` der VS Build Tools im PATH stehen.

## Sicherheit und Daten

- Nie echte Kundendaten. Demo-Daten sind frei erfunden (`tools/DemoData`).
- Passwörter und Testzugänge nie in den Chat, in Commits oder in Dokumentation schreiben.
  - Testserver-Passwörter liegen in den git-ignorierten Dateien `tools/dev-postgres/.env` und `tools/dev-mssql/.env`.
- Den privaten Schlüssel für die Update-Signatur nie erzeugen, halten oder einchecken. Das Signieren macht der Benutzer, siehe [docs/RELEASES.md](docs/RELEASES.md).
- Zero-Knowledge gegenüber der Datenbank: Inhalte sind Ende-zu-Ende verschlüsselt. Neue Felder gehören in die verschlüsselten Payloads, nicht in Klartext-Spalten.

## Bauen und Testen

```powershell
dotnet build src/ITDesk.App
dotnet test tests/ITDesk.Core.Tests
```

Integrationstests gegen Docker-Testserver (Konfiguration unter `tools/dev-postgres` und `tools/dev-mssql`):

```powershell
$env:ITDESK_TEST_PG = "1"; $env:ITDESK_TEST_MSSQL = "1"; dotnet test tests/ITDesk.Core.Tests
```

- PostgreSQL: `127.0.0.1:55432`
- SQL Server: `127.0.0.1:51433`
- Der SQL-Server-Treiber erreicht `localhost` nur über IPv4. IT-Desk bildet `localhost` deshalb auf `127.0.0.1` ab.

## Aufbau

| Pfad | Inhalt |
|---|---|
| `src/ITDesk.App` | Avalonia-Anwendung (Views, ViewModels, Controls) |
| `src/ITDesk.Core` | Domänenmodell, Interfaces |
| `src/ITDesk.Crypto` | Vault, Argon2id, Envelope-Verschlüsselung |
| `src/ITDesk.Data.Common` | Payloads und Codec, gemeinsam für Datei und Server |
| `src/ITDesk.Data.Sqlite` | `.itdesk`-Datei |
| `src/ITDesk.Data.Server` | Server-Datenquelle (lokale Kopie, Sync, E2E), datenbankneutral |
| `src/ITDesk.Data.PostgreSql`, `src/ITDesk.Data.SqlServer` | Backends: Schema, Setup, Dialekt |
| `src/ITDesk.Protocols.*` | RDP (IronRDP), SSH (SSH.NET), weitere Protokolle |
| `src/ITDesk.Terminal` | eigener VT100/xterm-Emulator |
| `tests/ITDesk.Core.Tests` | xUnit. Server-Szenarien laufen gegen beide Backends (`ServerScenarios.cs`) |
| `docs/` | Anleitungen, Technik, Roadmap |
