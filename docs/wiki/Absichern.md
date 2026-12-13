# Absichern – Checkliste

IT-Desk verschlüsselt alle Inhalte Ende-zu-Ende. Der Server sieht keine Passwörter oder Verbindungsdaten. Trotzdem
gehört eine Team-Datenbank abgesichert: Wer sie löschen oder sperren kann, legt dein Team lahm.

## Server
- [ ] Datenbank-Port nur aus dem Firmennetz bzw. VPN erreichbar, **nie direkt aus dem Internet**
- [ ] TLS erzwungen (PostgreSQL `hostssl`, SQL Server „Verschlüsselung erzwingen“), Clients prüfen das Zertifikat (Fingerabdruck oder eigene Zertifizierungsstelle, nie „nicht prüfen“)
- [ ] SSH nur mit Schlüssel, fail2ban oder vergleichbar
- [ ] Automatische Sicherheitsupdates für Betriebssystem und Container-Images (`docker compose pull && docker compose up -d`)
- [ ] Einrichtungskonto (`postgres`/`sa`) nur für Einrichtung und Updates; Passwort im Passwortmanager, nicht in Skripten

## Konten und Rechte in IT-Desk
- [ ] Mindestens zwei Administratoren, damit ein verlorenes Passwort nicht alles sperrt
- [ ] Rollen sparsam: „Nur lesen“ für Leute, die nur verbinden
- [ ] Ordnerberechtigungen über Gruppen (Team → Berechtigungen)
- [ ] Wer geht, wird unter **Team → Benutzer & Rechte** entfernt (der Team-Schlüssel wird dabei automatisch gewechselt)
- [ ] **Team → Richtlinien:** Höchstalter der Offline-Kopien setzen (z. B. 14 Tage)
- [ ] **Team → Richtlinien:** Abgleich mit Bitwarden nur erlauben, wenn Team-Passwörter in private Tresore dürfen
- [ ] Protokoll regelmäßig ansehen (Team → Protokoll); Sicherungen anderer Administratoren werden ohnehin gemeldet

## Clients
- [ ] Betriebssystem mit Festplattenverschlüsselung (BitLocker, FileVault, LUKS)
- [ ] Bildschirmsperre; in IT-Desk optional zweiter Faktor beim Start (Einstellungen → Sicherheit)
- [ ] Updates zulassen (Hilfe → Nach Updates suchen); Sicherheitsupdates meldet IT-Desk deutlich

## Sicherungen
- [ ] Tägliche Datenbanksicherung, mindestens eine Kopie außerhalb des Servers ([Backup-Dienst](Backup-Dienst.md))
- [ ] Der Backup-Dienst sichert mit eigenem Konto (`itdesk_backup`), nicht mit `postgres` oder `sa`
- [ ] Wiederherstellung einmal ausprobiert ([Sicherung und Notfall](Sicherung-und-Notfall.md))
