# IT-Desk – Gegenüberstellung: .NET vs. Rust vs. Qt/C++

> Stand 2026-12-03 · Grundlage für die Techstack-Entscheidung
> Anforderungen: native Desktop-App (kein Web-UI), Windows/macOS/Linux, RDP/SSH/Web-Sitzungen, `.itdesk`-Datei + PostgreSQL + SQL Server, Benutzerverwaltung, Offline-Cache mit Sync, höchste Sicherheit, schnell, Open Source.

## Die drei Kandidaten

| | **A: C# / .NET 10 + Avalonia** | **B: Rust + Slint (oder iced)** | **C: C++ + Qt 6 (Widgets/QML)** |
|---|---|---|---|
| Art der UI | Eigenes Rendering (Skia), Fluent-Look | Eigenes Rendering (Skia/FemtoVG), eigener Look | Qt Widgets: wirkt wie Systemsteuerelemente; QML: eigener Look |
| Reife UI-Framework | Hoch (seit 2013, großer Einsatz in Firmen) | Mittel (Slint 1.x stabil, aber kleineres Ökosystem) | Sehr hoch (seit 1995, KDE, viele Profi-Tools) |
| Lizenz UI | MIT | Slint: GPLv3 **oder** Royalty-free-Lizenz (Desktop erlaubt) · iced: MIT | LGPLv3 (dynamisch linken) oder teure kommerzielle Lizenz |

## Bewertung je Anforderung

Skala: ●●●●● sehr gut · ●●●○○ machbar · ●○○○○ schwierig

| Anforderung | .NET + Avalonia | Rust + Slint | Qt + C++ |
|---|---|---|---|
| **Native Desktop-App, 3 Plattformen** | ●●●●○ | ●●●●○ | ●●●●● |
| **RDP eingebettet** | ●●●●○ IronRDP-.NET-Bindings; unter Windows zusätzlich MS-RDP-ActiveX | ●●●●● IronRDP ist selbst Rust | ●●●●○ FreeRDP (C) lässt sich gut einbetten (macht KRDC so) |
| **SSH + Terminal** | ●●●○○ SSH.NET gut; Terminal-Control muss selbst gebaut werden | ●●●●○ russh + `alacritty_terminal` (VT-Parser/Grid); Rendering selbst bauen | ●●●○○ libssh gut; QTermWidget ist **GPL** → zwingt das Projekt auf GPL, sonst Eigenbau |
| **Web-Sitzungen** | ●●●●○ WebView2/WKWebView/WebKitGTK als Control | ●●●○○ `wry` als Child-Fenster, Integration in Slint-Layouts aufwendiger | ●●●●○ Qt WebEngine (Chromium) – sehr gut, aber +100 MB |
| **SQLite / `.itdesk`** | ●●●●● | ●●●●● (rusqlite/sqlx, SQLCipher einfach) | ●●●●○ |
| **PostgreSQL** | ●●●●● Npgsql | ●●●●● sqlx | ●●●●○ QPSQL / libpq |
| **SQL Server inkl. Windows/AD-Anmeldung** | ●●●●● Microsofts eigener Treiber | ●●○○○ `tiberius` (Community, wenig Pflege, Kerberos/AD eingeschränkt) | ●●●○○ über ODBC (MS-ODBC-Treiber muss installiert sein) |
| **Benutzerverwaltung / Migrationen** | ●●●●● EF Core Migrationen je Provider | ●●●○○ eigene Migrationen je DB | ●●●○○ eigene Migrationen je DB |
| **Kryptografie** | ●●●●● BCL + libsodium (NSec) | ●●●●● RustCrypto + `zeroize` | ●●●●○ libsodium/OpenSSL, sicher nur mit viel Disziplin |
| **Speichersicherheit** | ●●●●● Managed Code | ●●●●● Compiler-garantiert | ●●○○○ Buffer-Overflows/Use-after-free möglich – kritisch für Passwort-Software |
| **Geschwindigkeit / RAM** | ●●●●○ Start ~0,5–1 s (ReadyToRun), RAM ~80–150 MB | ●●●●● Start < 0,3 s, RAM ~30–60 MB | ●●●●● Start < 0,5 s, RAM ~40–80 MB |
| **Installationsgröße** | ●●●○○ ~50–80 MB (Runtime mitgeliefert) | ●●●●● ~10–25 MB | ●●●○○ ~40–70 MB, mit WebEngine >150 MB |
| **Entwicklungsgeschwindigkeit** | ●●●●● | ●●○○○ UI-Ökosystem jung, viel Eigenbau (TreeView, Docking, DataGrid) | ●●●○○ CMake/vcpkg, Build über 3 Plattformen aufwendig |
| **Fertige UI-Bausteine** (Baum, Tabs, Docking, Grid, Dialoge) | ●●●●● Dock.Avalonia, DataGrid, TreeDataGrid | ●●○○○ Docking & große Bäume selbst bauen | ●●●●● alles vorhanden (QDockWidget, QTreeView) |
| **Installer (MSI/DMG/AppImage)** | ●●●●● WiX, Velopack | ●●●●○ cargo-packager / cargo-wix | ●●●●○ WiX, macdeployqt, linuxdeploy |
| **Open-Source-Mitwirkende finden** | ●●●●○ viele Admins/Entwickler kennen C# | ●●●●○ Rust zieht Contributors an, aber wenige kennen Slint | ●●●○○ |
| **Ähnliche Produkte** | RDM, Royal TS, mRemoteNG | – (IronRDP als Bibliothek) | KRDC, Remmina (GTK, C) |

## Zusammenfassung

| | Stärken | Schwächen |
|---|---|---|
| **.NET + Avalonia** | Schnellster Weg zum Produkt · bester SQL-Server-/AD-Support · fertige UI-Bausteine · Managed Code = sicher · gleiche Plattform wie RDM/Royal TS | Größer und mehr RAM als Rust/C++ · Terminal-Control selbst bauen · kein echter Systemsteuerelement-Look |
| **Rust + Slint** | Am schnellsten und kleinsten · höchste Sicherheit · IronRDP und russh nativ | UI-Ökosystem unreif (Docking, Bäume, Grids selbst bauen) · SQL Server schwach · deutlich längere Entwicklungszeit |
| **Qt + C++** | Reifstes UI-Framework · wirkt am „nativsten“ · FreeRDP + WebEngine sehr ausgereift | C++-Speicherfehler sind für einen Passwort-Tresor ein echtes Risiko · QTermWidget erzwingt GPL · SQL Server nur über ODBC · Build-Komplexität |

## Empfehlung

**.NET 10 + Avalonia** passt am besten zu den Anforderungen. Den Ausschlag geben SQL Server mit Windows-/AD-Anmeldung, die Benutzerverwaltung wie in RDM und die fertigen UI-Bausteine (Ordnerbaum, Tabs, Docking). Bei gleicher Sicherheit ist das Produkt so am schnellsten fertig.

**Rust** lohnt sich, wenn minimale Größe und maximale Performance wichtiger sind als Entwicklungszeit und wenn SQL Server zweitrangig ist.

**Qt/C++** würde ich für eine Passwort-verwaltende Software nicht empfehlen. Der Hauptgrund ist die fehlende Speichersicherheit; hinzu kommt der GPL-Zwang durch QTermWidget.

### Entscheidung (2026-12-03)

Vorgabe: *am schnellsten, am wenigsten Ressourcen, bestes Ergebnis, ohne große Basteleien.*
Rust allein ist am schnellsten, erfordert aber den meisten Eigenbau (UI-Bausteine, SQL Server). Qt/C++ ist fertig und schnell, aber für Passwort-Software zu riskant.
→ **.NET 10 + Avalonia, kompiliert mit Native AOT, Dapper statt EF Core.** Native AOT erzeugt Maschinencode ohne JIT. Start und RAM rücken damit nahe an Rust heran, ohne auf fertige Bausteine und den Microsoft-SQL-Server-Treiber zu verzichten. Feste Performance-Budgets werden in CI gemessen.

**Hybrid ist bei .NET ohnehin eingebaut:** IronRDP ist Rust-Code, den .NET über die offiziellen Bindings aufruft. Weitere performancekritische Teile (z. B. Terminal-Parser) könnten später genauso als Rust-Bibliothek angebunden werden.
