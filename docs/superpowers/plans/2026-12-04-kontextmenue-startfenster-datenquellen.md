# Kontextmenü, Startfenster, Datenquellen-Zustand – Umsetzungsplan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Online-Punkt und Original-Logos für Datenbank-Datenquellen, Startfenster mit Ladebalken, RDM-artiges Kontextmenü mit neuen Funktionen, RDP/SSH-Text-Symbole.

**Architecture:** Reine Logik (Erreichbarkeit, Kopie eines Eintrags, Sitzungen eines Ordners sammeln) in Core/Data.Server mit xUnit-Tests; Oberfläche in Avalonia (XAML + CommunityToolkit.Mvvm) im bestehenden Stil. Logos als XAML-`DrawingImage` (Vektor, kein Paket). RDP/SSH-Abzeichen als neue Geometrien in `Icons.cs`, damit sie überall automatisch erscheinen.

**Tech Stack:** C# / .NET 10, Avalonia 12, Native AOT, CommunityToolkit.Mvvm, xUnit.

**Spec:** `docs/superpowers/specs/2026-12-04-kontextmenue-startfenster-datenquellen-design.md`

## Global Constraints

- AOT-kompatibel, kein neues NuGet-Paket, keine Reflection-Bindings (compiled bindings mit `x:DataType`).
- Oberfläche Deutsch, Benutzer wird geduzt; Code-Bezeichner Englisch, Kommentare Deutsch.
- Keine Commits ohne ausdrückliches OK des Benutzers; keine Claude-Attribution.
- Build-Ausgaben in ein temporäres Verzeichnis, wenn IT-Desk läuft; laufende IT-Desk-Prozesse nie beenden.
- Oberfläche testet der Benutzer; nur bauen + Unit-Tests.

## Review Focus

- Hostname nicht auflösbar / Port gefiltert → Prüfung endet nach 3 s mit „nicht erreichbar“, blockiert nie die Oberfläche (Test in Task 1).
- Datenquelle wechselt, während eine Prüfung läuft → Ergebnis landet nicht bei einer falschen Zeile (Zeilen werden per Location zugeordnet).
- Leerer Ordner / Ordner nur mit Zugangsdaten- und Dokument-Einträgen → „Ordner öffnen“ ausgeblendet bzw. öffnet nichts (Test in Task 3).
- Duplizieren eines Eintrags mit Passwort/OTP → Kopie hat dieselben Geheimnisse, eigene Id, Original bleibt unverändert (Test in Task 3).
- Erster Start (Assistent) und Start mit Datei-Argument → Startfenster schließt, bevor ein Dialog erscheint.

---

### Task 1: Erreichbarkeit, Online-Punkt, Logos

**Files:**
- Create: `src/ITDesk.Data.Server/ServerReachability.cs`
- Create: `src/ITDesk.App/Controls/VendorLogos.axaml` (ResourceDictionary mit `DrawingImage` `PostgreSqlLogo`, `SqlServerLogo`)
- Create: `assets/vendor-logos/` (Original-SVGs + `README.md` mit Quelle)
- Modify: `src/ITDesk.App/ViewModels/NodeViewModels.cs` (`RecentFileViewModel` → `ObservableObject`-Klasse)
- Modify: `src/ITDesk.App/ViewModels/MainViewModel.cs` (Prüf-Schleife, `SourceLogo`)
- Modify: `src/ITDesk.App/Views/MainWindow.axaml` (Umschalter, Popup-Liste, Startseiten-Liste), `src/ITDesk.App/App.axaml` (Dictionary einbinden)
- Test: `tests/ITDesk.Core.Tests/ServerReachabilityTests.cs`

**Interfaces:**
- Produces: `public static Task<bool> ServerReachability.ProbeAsync(string host, int port, TimeSpan timeout, CancellationToken ct = default)`
- Produces: `RecentFileViewModel` mit `ServerReachabilityState Reachability` (enum `Unknown, Reachable, Unreachable`), `bool ShowDot`, `IBrush DotBrush`, `string DotToolTip`, `IImage? Logo`, `bool HasLogo`

- [ ] Test `Probe_Open_Port_Is_Reachable` (lokaler `TcpListener` auf Port 0 → `true`), `Probe_Closed_Port_Is_Unreachable` (Listener starten, Port merken, stoppen → `false`), `Probe_Unresolvable_Host_Is_Unreachable` (`"nicht-vorhanden.invalid"` → `false`, Dauer < 4 s).
- [ ] Tests laufen rot, `ProbeAsync` implementieren (`TcpClient.ConnectAsync` mit verknüpftem Timeout-Token, alle Ausnahmen → `false`), Tests grün.
- [ ] Logos: Symbol-Teil der SVGs als `DrawingGroup` übertragen (PostgreSQL komplett, SQL Server ohne Schriftzug), Dictionary in `App.axaml` einbinden.
- [ ] `RecentFileViewModel` umbauen; aktive Quelle bekommt Punkt aus `SourceState`, andere Datenbanken aus `Reachability`, lokale Dateien keinen Punkt. Farben: erreichbar `Palette.Success`, nicht erreichbar `Palette.Warning`, unbekannt `MutedTextBrush`-Grau.
- [ ] `MainViewModel`: `DispatcherTimer` 30 s + Prüfung beim Öffnen des Umschalters (`Flyout.Opened`) und beim Befüllen der Liste; Ergebnis per Location zuordnen; Timer beim Beenden stoppen.
- [ ] XAML: in Umschalter, Popup und Startseite Logo statt `IconPath`, wenn `HasLogo`; Punkt unten rechts wie im Umschalter.
- [ ] `dotnet build` (temp) + `dotnet test` grün.

### Task 2: Startfenster

**Files:**
- Create: `src/ITDesk.App/Views/SplashWindow.axaml(.cs)`, `src/ITDesk.App/ViewModels/SplashViewModel.cs`
- Modify: `src/ITDesk.App/App.axaml.cs`, `src/ITDesk.App/ViewModels/MainViewModel.cs`, `src/ITDesk.App/ITDesk.App.csproj` (Logo `IT-Desk-gestapelt-*-600.png` als `AvaloniaResource`)

**Interfaces:**
- Produces: `SplashViewModel { string StepText; double Progress (0..1); bool IsIndeterminate; string Version }`
- Produces: `MainViewModel.InitializeAsync(string[] args, IProgress<StartupStep>? progress = null)`; `enum StartupStep { Settings, Connecting, Loading, Done }`; `event Action? MainViewModel.InteractionRequired` (vor jedem Dialog in `ShowDialogAsync`)

- [ ] Fenster randlos (`SystemDecorations="None"`, `WindowStartupLocation="CenterScreen"`, 480×300, abgerundet, `ShowInTaskbar="True"`), Logo hell/dunkel nach Design, `ProgressBar` + Schritttext + Version.
- [ ] `App`: Startfenster als erstes `MainWindow` zeigen, `MainViewModel.InitializeAsync` mit Fortschritt starten; bei `Done` oder `InteractionRequired` Hauptfenster zeigen, `desktop.MainWindow` umstellen, Startfenster schließen (mind. 600 ms nach Start).
- [ ] Texte: „Einstellungen laden …“, „Verbinde mit {Name} …“ (unbestimmt), „Einträge laden …“.
- [ ] Build + Tests grün.

### Task 3: Kontextmenü und neue Funktionen

**Files:**
- Create: `src/ITDesk.Core/EntryActions.cs`, `src/ITDesk.App/ViewModels/MainViewModel.TreeActions.cs`, `src/ITDesk.App/ViewModels/FolderPickerDialogViewModel.cs` + `Views/FolderPickerDialogView.axaml(.cs)`
- Modify: `src/ITDesk.App/Views/MainWindow.axaml` (Kontextmenü, KeyBindings), `src/ITDesk.App/Controls/Icons.cs` (fehlende Menü-Symbole)
- Test: `tests/ITDesk.Core.Tests/EntryActionsTests.cs`

**Interfaces:**
- Produces: `EntryActions.Duplicate(Entry source) : Entry` (neue Id, Name „{Name} (Kopie)“, gleicher Ordner, Version 0); `EntryActions.IsOpenable(ConnectionType t) : bool` (false für `Credential`); `EntryActions.CollectOpenable(IEnumerable<Entry> entries, IEnumerable<Folder> folders, Guid folderId) : IReadOnlyList<Entry>` (rekursiv, nach Name sortiert)
- Commands in `MainViewModel`: `OpenFolderCommand`, `ConnectWithCredentialsCommand`, `DuplicateCommand`, `RenameCommand`, `MoveToCommand`, `ExpandAllCommand`, `CollapseAllCommand`; Eigenschaft `string OpenFolderHeader` („Ordner öffnen (N Sitzungen)“)

- [ ] Tests: `Duplicate_Creates_New_Id_And_Copy_Name`, `Duplicate_Does_Not_Share_Mutable_Lists` (PortForwards der Kopie ändern → Original unverändert), `Collect_Is_Recursive_And_Skips_Credentials`, `Collect_Empty_Folder_Returns_Empty`.
- [ ] Rot → `EntryActions` implementieren → grün.
- [ ] Commands: Duplizieren speichert Kopie inkl. Passwort/OTP (`GetPasswordAsync`/`GetOtpAsync` → `PasswordChange`), öffnet dann den Editor; Umbenennen über `PromptDialogViewModel` (echo, Titel „Umbenennen“); Verschieben über Ordner-Auswahldialog (inkl. „Oberste Ebene“); Ordner öffnen mit Rückfrage ab 10; mit anderen Zugangsdaten über `CredentialsDialogViewModel(canSave: false)` → `LaunchAsync` mit geklonter Entry und Passwort-Override.
- [ ] Kontextmenü gemäß Spec mit Symbolen und `InputGesture`; Einträge per `IsVisible` an Auswahl gebunden; KeyBindings Strg+B, Strg+Umschalt+B, Strg+Plus/Minus (Haupt- und Ziffernblock) am `NavTree`.
- [ ] Build + Tests grün.

### Task 4: RDP/SSH-Abzeichen

**Files:** Modify: `src/ITDesk.App/Controls/Icons.cs`

- [ ] `Icons.Rdp` / `Icons.Ssh` ersetzen: abgerundetes Rechteck (24×24-Raster, Ecke 3) mit Strich-Buchstaben „RDP“ bzw. „SSH“ (je ca. 4,5 breit, 7 hoch), Typfarbe bleibt über `BrushForType`. Eigene Symbole der Sitzung haben weiter Vorrang (`NodeViewModel.Icon` unverändert).
- [ ] Build grün.

### Task 5: Abschluss

- [ ] `dotnet build ITDesk.slnx` (temp-Ausgabe), `dotnet test tests/ITDesk.Core.Tests` grün.
- [ ] AOT: `dotnet publish src/ITDesk.App -c Release -r win-x64 -o <temp>` (MSVC im PATH) ohne neue Trim/AOT-Warnungen.
- [ ] README „Neu in diesem Stand“ und ROADMAP ergänzen; Testhinweise für den Benutzer.
