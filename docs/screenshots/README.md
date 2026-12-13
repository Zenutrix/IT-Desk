# Screenshots für README und Website

Die Bilder erzeugt IT-Desk selbst (Screenshot-Modus, nur Debug-Builds, [ScreenshotTour.cs](../../src/ITDesk.App/Services/ScreenshotTour.cs)):
Die App öffnet die erfundene Demo-Datei, zeigt nacheinander die Ansichten und Dialoge, speichert ihr eigenes Fenster
als PNG (1440 × 900) und beendet sich. Die Website nutzt WebP-Kopien unter `website/assets/screenshots`. Vom übrigen Bildschirm wird nichts aufgenommen.

So neu erzeugen (PowerShell, im Repository):

```powershell
$demo = "$env:PUBLIC\Documents\IT-Desk\IT-Desk Demo.itdesk"   # neutraler Pfad, erscheint in der Statusleiste
dotnet run --project tools/DemoData -- $demo
dotnet build src/ITDesk.App -p:Version=0.1.0-beta.1 -o $env:TEMP\itdesk-shots-build
$env:ITDESK_PROFILE_DIR = "$env:TEMP\itdesk-shots-profile"    # leeres Profil, das eigene bleibt unberührt
$env:ITDESK_SCREENSHOTS = (Resolve-Path docs\screenshots).Path
$env:ITDESK_DEV_PASSWORD = "<Demo-Passwort aus tools/DemoData/Program.cs>"
& $env:TEMP\itdesk-shots-build\ITDesk.exe $demo
```

Für das Bild „Datenquellen“ sollte der Demo-Server laufen (`tools/dev-postgres`), sonst erscheint er als nicht erreichbar.
Vor dem Einchecken jedes Bild ansehen: keine echten Namen, Hosts, Pfade oder Benutzernamen.

| Datei | Inhalt |
|---|---|
| `hauptfenster.png` | Dunkles Design, Baum aufgeklappt, Übersicht der Datenquelle |
| `details.png` / `details-hell.png` | Details einer RDP-Sitzung (dunkel / hell) |
| `neuer-eintrag.png` | „Neuer Eintrag“ mit Typ-Kacheln und Herstellerlogos |
| `eintrag-bearbeiten.png` | Eintrag bearbeiten: Verbindung und Anmeldung auf einer Seite |
| `terminal.png` | Terminal-Tab mit erfundener Linux-Sitzung |
| `datenquellen.png` | „Datenquellen verwalten“ mit Demo-Datei und Demo-Server |
| `server-einrichten.png` | Assistent „Server einrichten“ (PostgreSQL) |
| `willkommen.png` | Einrichtungsassistent beim ersten Start |
| `hell.png` | Hauptfenster im hellen Design |
| `befehlskatalog.png` | Befehlsbausteine mit geöffnetem Katalog |
| `einstellungen-sicherheit.png` | Einstellungen, Bereich Sicherheit |
| `startbildschirm.png` | Startbildschirm (eigenes Fenster, 440 × 420) |
