# Plugins

IT-Desk lässt sich um eigene Sitzungstypen erweitern, etwa „WinSCP“, „Remmina“ oder ein Herstellerwerkzeug. Ein Plugin ist in **Stufe 1** ein **Manifest**, also eine Datei `plugin.json`. Es enthält keinen eigenen Code. Das Manifest legt fest:

- welche Felder eine Sitzung hat (Host, Port, Benutzer, Passwort, eigene Textfelder),
- welches Programm mit welchen Argumenten gestartet wird, getrennt für Windows, Linux und macOS,
- wie das Passwort übergeben wird (Umgebungsvariable oder Zwischenablage, nie in der Befehlszeile).

Warum nur Manifeste? IT-Desk ist mit Native AOT gebaut. Fremde .NET-DLLs lassen sich deshalb nicht nachladen. Das ist auch gewollt: Ein Manifest kann man vollständig lesen, bevor man es aktiviert. Später kommt **Stufe 2** dazu, mit Plugin-Programmen, die per JSON über stdin/stdout mit IT-Desk sprechen (siehe [ROADMAP.md](ROADMAP.md)).

## Installieren

1. In IT-Desk **Werkzeuge → Plugins → Ordner öffnen**.
   - Windows: `%APPDATA%\IT-Desk\plugins`
   - Linux: `~/.config/IT-Desk/plugins`
   - macOS: `~/Library/Application Support/IT-Desk/plugins`
2. Je Plugin einen Unterordner anlegen, darin `plugin.json` ablegen, zum Beispiel `plugins/winscp/plugin.json`.
3. **Neu einlesen**, Angaben prüfen (Programm, Argumente, Passwortübergabe), dann **Aktivieren**.
4. Ab jetzt steht der Typ unter **Neuer Eintrag** in seiner Kategorie.

Beim Aktivieren merkt sich IT-Desk den SHA-256 der Datei. **Ändert sich das Manifest, ist das Plugin automatisch wieder aus.** Du musst es dann neu prüfen und aktivieren. Aktivierungen gelten nur auf diesem Rechner. Sie stehen nicht in der Datenquelle.

Sitzungen eines Plugins liegen ganz normal verschlüsselt in der Datenquelle. Auf einem Rechner ohne das Plugin lassen sie sich ansehen und bearbeiten, aber nicht starten.

## Aufbau

```json
{
  "schema": 1,
  "id": "beispiel.winscp",
  "name": "WinSCP",
  "version": "1.0.0",
  "author": "Dein Name",
  "description": "Dateien per SFTP mit WinSCP öffnen",
  "category": "Dateien",
  "homepage": "https://winscp.net",
  "console": false,
  "fields": [
    { "key": "host", "label": "Host", "kind": "host", "required": true },
    { "key": "port", "label": "Port", "kind": "port", "default": "22" },
    { "key": "user", "label": "Benutzer", "kind": "username", "required": true },
    { "key": "password", "label": "Passwort", "kind": "password" },
    { "key": "path", "label": "Startordner", "kind": "text", "hint": "z. B. /var/www" }
  ],
  "launch": {
    "windows": { "program": "%ProgramFiles(x86)%\\WinSCP\\WinSCP.exe", "args": ["sftp://{user}@{host}:{port}{path}"] },
    "linux":   { "program": "winscp", "args": ["sftp://{user}@{host}:{port}{path}"] },
    "password": "clipboard"
  }
}
```

| Feld | Bedeutung |
|---|---|
| `schema` | Immer `1`. Andere Werte lehnt diese Version ab. |
| `id` | Eindeutig: Kleinbuchstaben, Ziffern, `.` und `-`, 3–64 Zeichen. Empfohlen ist `autor.programm`. Daran hängen die Sitzungen. |
| `name`, `version`, `author` | Pflicht. Erscheinen in der Verwaltung und unter „Neuer Eintrag“. |
| `description`, `category` | Beschreibung und Kategorie im Dialog „Neuer Eintrag“. Ohne `category` gilt „Plugins“. |
| `homepage` | Optional, nur `https://`. |
| `console` | `true`, wenn es ein Kommandozeilenprogramm ist. Unter Windows läuft es dann im eingebetteten Terminal-Tab. |
| `fields` | Höchstens 16 Felder (siehe unten). |
| `launch.windows` / `linux` / `macos` | Programm und Argumentliste je Betriebssystem. Mindestens eines ist Pflicht. |
| `launch.password` | `"env:NAME"`, `"clipboard"` oder `"none"`. |

### Felder

| `kind` | Landet in | Prüfung beim Start |
|---|---|---|
| `host` | Host der Sitzung | Hostname, IPv4 oder IPv6, kein führendes `-` |
| `port` | Port | 1–65535. `default` gilt, wenn leer. |
| `username` | Benutzername | keine Steuer- oder Sonderzeichen, kein führendes `-` |
| `domain` | Domäne | wie Benutzername |
| `password` | verschlüsseltes Passwort | darf **nie** als Platzhalter vorkommen |
| `text` | eigene Einstellung der Sitzung | keine Steuerzeichen, höchstens 1000 Zeichen |
| `url` | eigene Einstellung der Sitzung | nur `http://` oder `https://` |

`host`, `port`, `username`, `domain` und `password` darf es je höchstens einmal geben. `required: true` macht ein Feld zur Pflicht. `hint` erscheint als Platzhaltertext.

### Argumente und Platzhalter

- `{key}` wird durch den Wert des Felds ersetzt. Erlaubt sind nur Schlüssel aus `fields`.
- Bleibt ein Platzhalter leer, **entfällt das ganze Argument**. Aus `"/path={path}"` wird ohne Pfad gar nichts.
- Jedes Argument geht **einzeln** an das Programm. Es gibt keine Shell, keine Anführungszeichen-Regeln und keine Verkettung mit `&&` oder `|`.
- Ein Feldwert darf ein Argument nicht zur Option machen. Beginnt ein Argument mit einem Platzhalter, darf der Wert nicht mit `-` anfangen.

### Programm

- Fester Pfad oder Programmname, der im `PATH` gesucht wird. Am Anfang sind `%ProgramFiles%`, `%ProgramFiles(x86)%`, `%LocalAppData%`, `%AppData%` und `~/` erlaubt.
- Keine Platzhalter im Programmpfad.
- **Verboten** sind Shells und Interpreter, weil sie Argumente als Befehl auswerten würden: `cmd`, `powershell`, `pwsh`, `bash`, `sh`, `python`, `node`, `wscript`, `mshta`, `osascript`, `env`, `sudo` und weitere. Ebenso Skriptdateien wie `.bat`, `.cmd`, `.ps1`, `.sh`, `.vbs`, `.js` und `.lnk`.

### Passwort

- `"env:NAME"`: Das Passwort steht nur in der Umgebung des gestarteten Programms. Der Name muss aus Großbuchstaben, Ziffern und `_` bestehen und `PASS`, `PWD`, `SECRET` oder `TOKEN` enthalten. Damit lassen sich `PATH` oder `LD_PRELOAD` nicht umlenken.
- `"clipboard"`: IT-Desk legt das Passwort beim Start in die Zwischenablage. Sie wird wie üblich nach kurzer Zeit geleert.
- `"none"`: Das Passwort wird nicht übergeben.

## Was IT-Desk prüft

Ein Manifest mit einem einzigen Fehler ist **unbrauchbar**. IT-Desk repariert nichts. Die Verwaltung zeigt alle Fehler im Klartext. Geprüft wird:

- Schema-Version, gültiges JSON, höchstens 64 KB,
- Pflichtangaben, Längen und Steuerzeichen,
- unbekannte Feldarten und Platzhalter,
- doppelte Felder und doppelte IDs,
- Passwort in der Befehlszeile,
- Shells, Interpreter und Skripte als Programm,
- unzulässige Umgebungsvariablen.

## Plugins teilen

Community-Plugins sind einfach ein Ordner mit `plugin.json`, gern mit einer README daneben. Vor dem Aktivieren zeigt IT-Desk genau den Aufruf, der gestartet wird. Lies ihn: Ein Plugin startet das angegebene Programm mit den Daten deiner Sitzung.
