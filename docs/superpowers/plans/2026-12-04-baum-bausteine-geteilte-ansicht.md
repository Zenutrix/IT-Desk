# Baum, Bausteine, geteilte Ansicht – Umsetzungsplan

> Ausführung: superpowers:executing-plans (inline).

**Goal:** Die fünf Funktionen aus dem Design umsetzen.
**Spec:** `docs/superpowers/specs/2026-12-04-baum-bausteine-geteilte-ansicht-design.md`
**Tech Stack:** .NET 10, Avalonia 12.2.1, CommunityToolkit.Mvvm, xUnit.

## Global Constraints

- AOT-kompatibel, keine neuen Pakete. Kommentare und Oberfläche Deutsch, Bezeichner Englisch.
- Build-Ausgabe in temporäres Verzeichnis. Kein Commit ohne OK.

## Review Focus

1. Ordner auf eigenen Unterordner ziehen → abgelehnt, nichts gespeichert.
2. Ordner und ein Eintrag darin gleichzeitig markiert, löschen/verschieben → Eintrag wird nicht doppelt behandelt.
3. Baustein mit Windows-Zeilenenden → jede Zeile genau einmal als Enter gesendet.
4. Rechter Tab wird geschlossen → Teilung endet, linke Seite zeigt weiter einen Tab.
5. Rechten Tab in der Tab-Leiste anklicken → linke Seite zeigt ihn nicht doppelt.

---

### Task 1: Farbschema „IT-Desk Schwarz“
- Modify `src/ITDesk.Terminal/TerminalThemes.cs`: neues Theme Key `itdesk-black`, Name „IT-Desk Schwarz“, Hintergrund `0x000000`, Cursor `0x65B4FF`, Auswahl `0x247BCC`.
- Test `SshExtrasTests.Black_theme_is_dark_with_black_background`.

### Task 2: Baum-Logik (Core)
- Create `src/ITDesk.Core/TreeMoves.cs`:
  - `static bool CanMoveFolder(IEnumerable<Folder> folders, Guid folderId, Guid? targetParentId)` – false bei Ziel = Ordner selbst oder Nachfahre.
  - `static IReadOnlyList<Guid> TopLevelSelection(IEnumerable<(Guid Id, bool IsFolder, Guid? ParentId)> selected, IEnumerable<Folder> folders)` – entfernt Knoten, deren Vorfahr-Ordner ebenfalls markiert ist.
- Tests `TreeMovesTests` (Ziel selbst, Nachfahre, Geschwister, Wurzel; Auswahl mit Ordner + Inhalt; Zyklus).

### Task 3: Mehrfachauswahl + Drag & Drop (App)
- `MainWindow.axaml`: TreeView `SelectionMode="Multiple"`, `DragDrop.AllowDrop`, Kontextmenü-Einträge für Mehrfachauswahl (`IsMultiSelection`).
- `MainWindow.axaml.cs`: SelectionChanged → `Vm.SetTreeSelection(...)`; PointerPressed/Moved/Released startet `DragDrop.DoDragDropAsync` mit In-Process-Format; DragOver hebt Ziel-`TreeViewItem` hervor (Klasse `dropTarget`); Drop → `Vm.MoveNodesAsync(ids, targetFolderId)`.
- `MainViewModel.TreeActions.cs`: `MultiSelection`, `IsMultiSelection`, `OpenSelectedCommand`, `DeleteSelectedCommand`, `MoveNodesAsync(IReadOnlyList<Guid>, Guid?)`; `MoveTo` nutzt bei Mehrfachauswahl alle Knoten.

### Task 4: Befehlsbausteine
- Create `src/ITDesk.Core/CommandSnippet.cs`: `Id`, `Name`, `Text`, `AppendEnter`; `string ToTerminalInput()` (CRLF/LF → CR, optional abschließendes CR).
- `AppSettings.CommandSnippets` + JSON-Kontext.
- Dialog `SnippetsDialogViewModel` / `SnippetsDialogView` (Liste, Name, Text, Enter-Schalter, Warnhinweis), Menü Extras → Befehlsbausteine.
- Schaltfläche „Bausteine“ (Flyout) in `SshTabView` und `ConsoleTabView`, sendet über `SendInput`.
- Tests `CommandSnippetTests`, Einstellungs-Roundtrip.

### Task 5: Geteilte Ansicht
- `MainViewModel`: `SplitTab`, `LeftTab`, `IsSplit`, `SplitRightCommand(tab)`, `UnsplitCommand`; Schließen des rechten Tabs hebt die Teilung auf; Auswahl des rechten Tabs in der Leiste fokussiert rechts statt ihn links zu zeigen.
- `TabViewModel.IsSplitRight` für Markierung in der Leiste.
- `MainWindow.axaml`: TabControl-Inhalt ausblenden, eigener Grid mit `ContentControl` links (`LeftTab`), `GridSplitter`, `ContentControl` rechts (`SplitTab`); Tab-Kontextmenü.

### Task 6: Abschluss
- `dotnet build`, `dotnet test`, AOT-Publish in Temp; README/ROADMAP ergänzen.
