# Design: Kontextmenü, Startfenster, Datenquellen-Zustand

Stand: 4. Dezember 2026. Drei unabhängige Teile, Reihenfolge der Umsetzung: (1) Datenquellen-Zustand und Logos, (2) Startfenster, (3) Kontextmenü.

## Warum

IT-Desk soll sich im Alltag so flüssig bedienen lassen wie RDM: ein aufgeräumtes Rechtsklick-Menü mit Symbolen und Kürzeln, ein Startfenster mit Logo statt eines leeren Hauptfensters, und auf einen Blick sehen, welche Team-Datenbank erreichbar ist.

## Nicht-Ziele

- Kein Auschecken, keine Wiedergabeliste, keine Makros, kein Import/Export (siehe CLAUDE.md).
- Keine Mehrfachauswahl im Baum (vorerst).
- Keine Firmenlogos außer PostgreSQL und Microsoft SQL Server.
- Kein neues NuGet-Paket.

## 1. Datenquellen-Zustand und Logos

**Punkt:** In der Datenquellen-Liste (Umschalter-Popup und Startseite) bekommt jede Datenbank-Datenquelle einen Punkt unten rechts am Symbol, wie heute beim aktiven Umschalter. Lokale Dateien bekommen keinen Punkt.

- Aktive Datenquelle: echter Zustand (`SourceState`: Online grün, Offline orange, Verbinde … grau).
- Andere Datenbanken: TCP-Verbindungsversuch auf Host:Port aus dem `ServerProfile`, Zeitlimit 3 s, alle 30 s im Hintergrund und sofort beim Öffnen des Popups. Erreichbar = grün, nicht erreichbar = orange, noch unbekannt = grau. Keine Anmeldung, kein Passwort.
- Tooltip am Punkt: „Server erreichbar“ / „Server nicht erreichbar“ / „Wird geprüft …“.

**Logos:** Statt des allgemeinen Datenbank-Symbols das Original-Logo (PostgreSQL-Elefant, SQL-Server-Symbol ohne Schriftzug) überall dort, wo eine Datenbank-Datenquelle angezeigt wird: Umschalter, Popup-Liste, Startseite, Datenquellen-Dialog. Umsetzung als Avalonia-`DrawingImage` (Vektor, mehrfarbig, AOT-sicher), von Hand aus den SVGs übertragen. Quellen: wiki.postgresql.org (offiziell), Wikipedia (SQL Server). Die SVG-Quelldateien kommen nach `assets/vendor-logos/` mit Herkunftsangabe.

**Ansätze:** (a) TCP-Port-Prüfung – gewählt: schnell, ohne Zugangsdaten. (b) Echte Anmeldung – verworfen: langsam, braucht Passwörter jeder Quelle. (c) Nur aktive Quelle – verworfen, das gibt es schon.

## 2. Startfenster

- Eigenes randloses Fenster (ca. 480 × 300, mittig, abgerundet, Design hell/dunkel nach Einstellung), Logo „gestapelt“ aus `assets/branding`, darunter ein Ladebalken mit Schritttext und Versionsnummer.
- Echte Schritte: „Einstellungen laden“ → „Datenquelle verbinden“ → „Einträge laden“ → fertig. Der Balken zeigt den Schritt, nicht eine erfundene Animation; bei einer langen Datenbankverbindung läuft er im Schritt unbestimmt.
- Danach öffnet das Hauptfenster, das Startfenster schließt sich.
- Braucht die Datenquelle ein Passwort, beim ersten Start (Assistent) oder bei einem Fehler: Startfenster schließt sofort, Hauptfenster übernimmt mit dem jeweiligen Dialog.
- Mindestanzeigedauer ca. 600 ms, damit es nicht nur aufblitzt.

**Ansätze:** (a) Eigenes Fenster vor dem Hauptfenster – gewählt, entspricht RDM. (b) Overlay im Hauptfenster – verworfen, weniger „Startfenster“-Gefühl.

## 3. Kontextmenü im Baum

Mit Symbolen (aus `Icons.cs`) und Tastenkürzeln rechts. Passt ein Eintrag nicht zur Auswahl, wird er ausgeblendet (nicht ausgegraut). ★ = neu.

**Auf einer Sitzung:**

```
Sitzung öffnen                     Enter
Öffnen mit                         ›  Extern (mstsc / Terminal / Browser)
                                      ★ Mit anderen Zugangsdaten …
                                      Dateien (SFTP) · Seriell über LAN (SOL)
Passwort anzeigen
Benutzername und Passwort kopieren
Benutzernamen kopieren             Strg+B
Passwort kopieren                  Strg+Umschalt+B
────
Neuer Eintrag …                    Strg+N
Hinzufügen                         ›  RDP · SSH · Web · VNC · Ordner
Bearbeiten                         ›  Bearbeiten (F2) · ★ Duplizieren · ★ Umbenennen
★ Verschieben nach …
Löschen                            Entf
────
Zwischenablage                     ›  Host · URL · Name · Domäne · Einmalcode
Favorit an/aus
────
★ Alle erweitern                   Strg +
★ Alle reduzieren                  Strg -
Berechtigungen …                   (nur Team-Admin, nur Ordner)
```

**Auf einem Ordner:** oben „★ Ordner öffnen (N Sitzungen)“ – öffnet alle Sitzungen darunter (rekursiv) als Tabs; ab 10 Sitzungen vorher eine Rückfrage.

**Neue Funktionen im Detail:**

- *Mit anderen Zugangsdaten:* fragt Benutzer/Passwort ab und verbindet einmalig damit, ohne zu speichern.
- *Duplizieren:* Kopie „Name (Kopie)“ im selben Ordner, inkl. verschlüsselter Felder, öffnet direkt den Editor.
- *Umbenennen:* kleiner Eingabedialog nur für den Namen.
- *Verschieben nach …:* Dialog mit Ordnerbaum; Team-Berechtigungen gelten wie beim Verschieben per Drag & Drop.
- *Alle erweitern/reduzieren:* klappt den ganzen Baum auf/zu; Kürzel Strg+Plus / Strg+Minus (auch Ziffernblock), nur wenn der Baum den Fokus hat, damit Terminal-Kürzel unberührt bleiben.

## 4. Text-Symbole für RDP und SSH

Statt der heutigen Linien-Symbole bekommen RDP- und SSH-Sitzungen ein kleines Abzeichen: abgerundetes Quadrat in der Typfarbe (RDP blau, SSH grün wie heute), darin „RDP“ bzw. „SSH“ in fetter, schmaler Schrift. Gilt überall, wo das Typ-Symbol erscheint: Baum, Tabs, Übersicht, Neuer-Eintrag-Dialog, Kontextmenü.

- Umsetzung als eigenes Control (Rahmen + Text), das dort einspringt, wo heute `IconPath` mit dem Typ-Symbol steht; kein Bild, damit es in jeder Größe scharf bleibt.
- Eigene Symbole oder Farben, die der Benutzer pro Sitzung gewählt hat, haben weiter Vorrang.
- Andere Typen (Web, VNC, …) behalten ihre Symbole.
- Bei 15 px ist der Text sehr klein (ca. 6–7 px). Falls er dort nicht lesbar ist: im Baum zwei Buchstaben-Varianten prüfen, Entscheidung beim Testen durch den Benutzer.

## Bereits erledigt

- Trennlinie zwischen Tab-Leiste und Inhalt (`MainWindow.axaml`).

## Dem Umsetzer überlassen

Genaue Symbolwahl je Menüeintrag, Abstände und Farben im Rahmen des bestehenden Stils, Aufteilung in ViewModel-Dateien, Tests für die Logik (Port-Prüfung, Duplizieren, Ordner-Sitzungen zählen). Die Oberfläche testet der Benutzer selbst.
