# Baum-Bedienung, Befehlsbausteine, geteilte Ansicht, „IT-Desk Schwarz“

Stand: 4. Dezember 2026. Vom Benutzer im Chat abgenommen („Ja, passt so“).

## Warum

Nach dem RDM-artigen Kontextmenü soll IT-Desk im Alltag schneller zu bedienen sein: Einträge per Maus ordnen, mehrere auf einmal bearbeiten, wiederkehrende Befehle nicht abtippen, zwei Sitzungen gleichzeitig sehen, und ein schwarzes Terminal als Alternative zum blauen Standard.

## Ziele

1. **Farbschema „IT-Desk Schwarz“:** reines Schwarz, helle Schrift, IT-Desk-Blau für Cursor und Auswahl. Standard bleibt „IT-Desk Dunkel“.
2. **Drag & Drop im Baum:** Einträge und Ordner auf einen Ordner ziehen verschiebt sie dorthin, auf freie Fläche verschiebt auf die oberste Ebene. Zielordner wird hervorgehoben. Ordner in sich selbst oder einen Unterordner wird abgelehnt. Speichern wie „Verschieben nach …“ (gleiche Berechtigungsprüfung bei Team-Datenbanken).
3. **Mehrfachauswahl:** Strg- und Umschalt-Klick. Bei mehreren markierten Knoten zeigt das Kontextmenü nur „Öffnen (N)“, „Verschieben nach …“, „Löschen (N)“ (eine Rückfrage). Übersicht und Bearbeiten beziehen sich auf den zuletzt angeklickten Knoten. Drag & Drop zieht alle markierten Knoten.
4. **Befehlsbausteine, nur persönlich:** in den lokalen Einstellungen wie die persönlichen Hervorhebungsregeln. Name, Befehlstext (auch mehrzeilig), „Enter anhängen“. Schaltfläche „Bausteine“ in SSH- und Konsolen-Tabs, ein Klick sendet. Verwalten unter Extras → Befehlsbausteine, mit Hinweis, dass die Einstellungsdatei nicht verschlüsselt ist und keine Passwörter hineingehören. Keine Platzhalter in Version 1.
5. **Geteilte Ansicht:** Tab-Kontextmenü „Rechts daneben anzeigen“. Rechter Bereich mit verschiebbarer Trennlinie. Tab-Leiste wechselt die linke Seite, der rechte Tab bleibt und ist markiert. „Teilung aufheben“ oder Schließen des rechten Tabs beendet die Teilung.

## Nicht-Ziele

- Geteilte Befehlsbausteine im Team (bewusst abgewählt).
- Platzhalter in Bausteinen, eigene Tab-Leiste pro Seite, mehr als zwei Bereiche.

## Ansätze

- Bausteine: persönlich + gemeinsam (wie Hervorhebungsregeln) vs. nur persönlich. **Gewählt: nur persönlich**, keine Schemaänderung in den Datenquellen.
- Geteilte Ansicht: eine Tab-Leiste + fester rechter Tab vs. zwei Tab-Leisten (VS Code). **Gewählt: eine Tab-Leiste**, weniger Aufwand und weniger Risiko mit WebView2.

## Einschränkungen

- Native AOT, keine neuen Pakete, Oberfläche auf Deutsch (Du-Form).
- Bausteine liegen unverschlüsselt in `settings.json`; Zero-Knowledge betrifft nur Datenquellen.

## Dem Umsetzer überlassen

Genaue Farben des Schwarz-Schemas, Hervorhebung beim Ziehen, Anordnung der Baustein-Schaltfläche.
