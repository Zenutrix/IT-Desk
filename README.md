<p align="center">
  <img src="assets/branding/01_Logos/original/IT-Desk-horizontal-original-600.png" alt="IT-Desk" width="360">
</p>

**IT-Desk** ist ein quelloffener Remote-Connection-Manager für Windows, macOS und Linux: RDP-, SSH- und Web-Sitzungen in Ordnern organisieren, lokal in einer verschlüsselten `.itdesk`-Datei oder im Team über PostgreSQL bzw. Microsoft SQL Server – mit Offline-Cache und Synchronisation.

> Status: Phase 0 (Fundament). Noch nicht einsatzbereit.

## Technik

C# / .NET 10 · Avalonia 12 · Native AOT · Dapper · IronRDP · SSH.NET · NSec (libsodium)
Details: [docs/TECHSTACK.md](docs/TECHSTACK.md) · Vergleich: [docs/VERGLEICH-TECHSTACK.md](docs/VERGLEICH-TECHSTACK.md) · Messungen: [docs/MESSUNGEN.md](docs/MESSUNGEN.md)

## Entwickeln

Voraussetzungen: .NET SDK 10, für Native-AOT-Builds unter Windows zusätzlich die Visual Studio Build Tools mit C++-Workload.

```powershell
dotnet build ITDesk.slnx
dotnet run --project src/ITDesk.App
```

Native-AOT-Release bauen:

```powershell
dotnet publish src/ITDesk.App -c Release -r win-x64 -o artifacts/app
```

Software-Rendering erzwingen (z. B. in VMs): Umgebungsvariable `ITDESK_RENDER=software`.

Demo-Datei mit fiktiven Beispieldaten erzeugen (Passwort steht in [tools/DemoData/Program.cs](tools/DemoData/Program.cs)):

```powershell
dotnet run --project tools/DemoData
```

## Funktionen (Stand 0.1)

- `.itdesk`-Datei anlegen/öffnen, Master-Passwort, vollständig verschlüsselt, Sperren (Strg+L)
- Ordnerbaum mit Unterordnern, Sitzungen vom Typ RDP, SSH und Web; anlegen, bearbeiten, verschieben, löschen
- Suche über Name, Host, URL, Benutzer, Beschreibung (Strg+K)
- Übersicht mit Kopieren-Buttons; Passwort anzeigen/kopieren (Zwischenablage wird nach 30 s geleert)
- **SSH eingebettet in Tabs**: eigenes xterm-kompatibles Terminal (256 Farben/Truecolor, UTF-8, vim/top/htop, Maus, Scrollback, Markieren & Kopieren), Host-Schlüssel-Prüfung mit Warnung bei Änderung, Anmeldung per Passwort, Rückfrage (z. B. Einmalcode) oder Schlüssel aus `~/.ssh`
- RDP extern über mstsc bzw. FreeRDP mit hinterlegten Zugangsdaten, Web im Standardbrowser, SSH optional im System-Terminal
- Schnellverbindung in der Statusleiste (SSH: `benutzer@host:port`), Favoriten, helles/dunkles Design

### Terminal-Tastenkürzel

| Kürzel | Aktion |
|---|---|
| Strg+C mit Markierung · Strg+Umschalt+C | Kopieren |
| Strg+Umschalt+V · Umschalt+Einfg · mittlere Maustaste | Einfügen |
| Umschalt+Bild↑/↓ · Mausrad | Scrollback |
| Strg+Mausrad | Schriftgröße |
| Strg+Tab / Strg+Umschalt+Tab | Tab wechseln |
| Enter (nach Verbindungsende) | Erneut verbinden |

Bekannte Host-Schlüssel liegen in `%APPDATA%\IT-Desk\known_hosts.json` (macOS/Linux: `~/.config/IT-Desk/`).

## Struktur

| Pfad | Inhalt |
|---|---|
| `src/ITDesk.App` | Avalonia-Desktop-App |
| `src/ITDesk.Core` | Domänenmodell, Interfaces, Sync |
| `src/ITDesk.Crypto` | Tresor, Schlüsselableitung, Verschlüsselung |
| `src/ITDesk.Data.*` | `.itdesk`/SQLite, PostgreSQL, SQL Server |
| `src/ITDesk.Protocols.*` | RDP, SSH, Web |
| `src/ITDesk.Terminal` | Terminal-Emulator (VT100/xterm), unabhängig von der Oberfläche |
| `tools/AotProbe` | Prüft, ob alle Kernbibliotheken unter Native AOT laufen |
| `tools/DemoData` | Erzeugt eine Demo-`.itdesk`-Datei mit fiktiven Daten |
| `assets/branding` | Logo-Paket |
