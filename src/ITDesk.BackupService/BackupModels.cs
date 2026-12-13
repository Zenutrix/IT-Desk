using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ITDesk.BackupService;

public enum DatabaseKind { PostgreSql, SqlServer }

public enum TargetKind { Folder, Sftp, Ftp }

public enum FtpMode { Explicit, Implicit, Plain }

/// <summary>Wohin eine Sicherung kopiert wird.</summary>
public sealed class BackupTarget
{
    public TargetKind Kind { get; set; }

    /// <summary>Ordner (lokal, UNC wie \\nas\sicherung oder eingehängte Freigabe) bzw. Verzeichnis auf dem SFTP-/FTP-Server.</summary>
    public string Path { get; set; } = "";

    public string Host { get; set; } = "";
    public int Port { get; set; }
    public string User { get; set; } = "";
    public string Password { get; set; } = "";
    public FtpMode FtpMode { get; set; } = FtpMode.Explicit;

    /// <summary>Beim ersten Verbinden gemerkter Host-Schlüssel (SFTP) bzw. Zertifikat (FTPS); danach muss er passen.</summary>
    public string Fingerprint { get; set; } = "";

    /// <summary>Nur für die Anzeige: Ist ein Kennwort gespeichert?</summary>
    public bool HasPassword { get; set; }

    /// <summary>Aus der Oberfläche: gemerkten Fingerabdruck verwerfen (Server bewusst neu aufgesetzt).</summary>
    public bool ResetFingerprint { get; set; }

    public string Describe() => Kind switch
    {
        TargetKind.Folder => $"Ordner {Path}",
        TargetKind.Sftp => $"SFTP {User}@{Host}:{Path}",
        _ => $"{(FtpMode == FtpMode.Plain ? "FTP" : "FTPS")} {User}@{Host}:{Path}",
    };
}

/// <summary>Ein Sicherungsauftrag: welche Datenbank, wann, wohin, wie viele aufheben.</summary>
public sealed partial class BackupJob
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public DatabaseKind Kind { get; set; }
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; }
    public string Database { get; set; } = "itdesk";
    public string User { get; set; } = "";
    public string Password { get; set; } = "";

    /// <summary>
    /// Docker-Container der Datenbank (z. B. itdesk-postgres aus itdesk-server-setup.sh). Dann laufen pg_dump bzw. die
    /// Sicherungsdatei im Container; sonst pg_dump auf diesem Rechner bzw. <see cref="ServerBackupDir"/>.
    /// </summary>
    public string Container { get; set; } = "";

    /// <summary>SQL Server ohne Container: Ordner auf diesem Rechner, in den der SQL Server schreiben darf.</summary>
    public string ServerBackupDir { get; set; } = "";

    /// <summary>Zertifikat des Datenbankservers nicht prüfen (selbst signiert im eigenen Netz).</summary>
    public bool TrustServerCertificate { get; set; } = true;

    /// <summary>Uhrzeiten (Ortszeit des Servers), z. B. „02:15“.</summary>
    public List<string> Times { get; set; } = ["02:15"];

    /// <summary>So viele Sicherungen bleiben je Ziel liegen.</summary>
    public int Keep { get; set; } = 14;

    /// <summary>Ergebnis an IT-Desk melden (alle Benutzer sehen Fehlschläge).</summary>
    public bool Report { get; set; } = true;

    public List<BackupTarget> Targets { get; set; } = [];

    /// <summary>
    /// Dateinamen tragen die Auftrags-ID: Die Aufbewahrung findet die eigenen Sicherungen auch nach dem
    /// Umbenennen, und ein neuer Auftrag gleichen Namens fasst fremde nie an. Fehlt das Kennzeichen, stammt der Auftrag
    /// aus einer älteren Version (siehe <see cref="LegacyPrefix"/>).
    /// </summary>
    public bool FilesById { get; set; }

    /// <summary>
    /// Namensanfang der Sicherungen, die dieser Auftrag nach dem alten Schema (ohne ID) angelegt hat (z. B. „itdesk-nachts-“). Einmal beim
    /// Umstellen festgehalten und danach nie mehr aus dem Namen abgeleitet: Diese alten Dateien räumt nur dieser Auftrag auf.
    /// </summary>
    public string? LegacyPrefix { get; set; }

    /// <summary>Nur für die Anzeige.</summary>
    public bool HasPassword { get; set; }

    public int EffectivePort => Port > 0 ? Port : Kind == DatabaseKind.PostgreSql ? 5432 : 1433;

    [GeneratedRegex("^[A-Za-z0-9_]{1,63}$")]
    private static partial Regex SafeName();

    /// <summary>Datenbankname, der gefahrlos in SQL-Befehle darf.</summary>
    public static bool IsSafeDatabase(string name) => SafeName().IsMatch(name);

    // Erstes Zeichen kein „-“: Der Name landet als Argument bei docker und darf dort nicht als Option gelten.
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$")]
    private static partial Regex SafeContainer();

    /// <summary>Datenbank auf diesem Rechner (dann darf ein selbst signiertes Zertifikat ungeprüft bleiben).</summary>
    public static bool IsLoopback(string host) =>
        host.Trim().ToLowerInvariant() is "127.0.0.1" or "localhost" or "::1" or "[::1]";

    /// <summary>Verständliche Probleme; leer = in Ordnung.</summary>
    public List<string> Validate()
    {
        var p = new List<string>();
        if (string.IsNullOrWhiteSpace(Name)) p.Add("Gib dem Auftrag einen Namen.");
        if (!SafeName().IsMatch(Database)) p.Add("Datenbank: nur Buchstaben, Ziffern und _ (z. B. itdesk).");
        if (string.IsNullOrWhiteSpace(Host)) p.Add("Server fehlt (z. B. 127.0.0.1).");
        if (string.IsNullOrWhiteSpace(User)) p.Add("Sicherungskonto fehlt (z. B. itdesk_backup).");
        else if (BackupAccount.IsAdminName(User))
            p.Add($"„{User}“ ist das Admin-Konto. Nimm ein eigenes Sicherungskonto – der Assistent legt es dir an.");
        if (Container.Length > 0 && !SafeContainer().IsMatch(Container)) p.Add("Container: nur Buchstaben, Ziffern, Punkt, _ und -, am Anfang ein Buchstabe oder eine Ziffer.");
        if (TrustServerCertificate && Kind == DatabaseKind.SqlServer && !string.IsNullOrWhiteSpace(Host) && !IsLoopback(Host))
            p.Add("„Zertifikat nicht prüfen“ geht nur, wenn die Datenbank auf diesem Rechner läuft. Bei einem anderen Server muss sein Zertifikat hier vertrauenswürdig sein.");
        if (Kind == DatabaseKind.SqlServer && Container.Length == 0 && string.IsNullOrWhiteSpace(ServerBackupDir))
            p.Add("SQL Server ohne Container: Ordner angeben, in den der SQL Server die Sicherung schreiben darf.");
        if (Times.Count == 0 || !BackupSchedule.TryParseTimes(string.Join(',', Times), out _)) p.Add("Uhrzeit im Format HH:MM angeben, mehrere mit Komma.");
        if (Keep is < 1 or > 1000) p.Add("Aufbewahren: 1 bis 1000 Sicherungen.");
        if (Targets.Count == 0) p.Add("Mindestens ein Ziel angeben (Ordner, SFTP oder FTP).");
        foreach (var t in Targets)
        {
            if (string.IsNullOrWhiteSpace(t.Path)) p.Add($"Ziel {t.Kind}: Ordner bzw. Verzeichnis fehlt.");
            if (t.Kind != TargetKind.Folder && (string.IsNullOrWhiteSpace(t.Host) || string.IsNullOrWhiteSpace(t.User)))
                p.Add($"Ziel {t.Kind}: Server und Anmeldename angeben.");
        }
        return p;
    }

    /// <summary>
    /// Speichern aus der Oberfläche: Leere Kennwörter heißen „unverändert“ (die Oberfläche bekommt sie nie zu sehen).
    /// Gemerkte Fingerabdrücke gelten nur, solange Ziel-Server und -Port gleich bleiben.
    /// </summary>
    public static BackupJob MergeSecrets(BackupJob incoming, BackupJob? stored)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        if (stored is null) return incoming;
        // Datenbank-Kennwort nur behalten, solange alles gleich bleibt, wohin es geschickt wird. Sonst ließe es sich über
        // „Verbindung prüfen“ an einen eigenen Port, Server oder Container umleiten.
        if (incoming.Password.Length == 0 && incoming.Kind == stored.Kind && incoming.Host == stored.Host && incoming.Port == stored.Port
            && incoming.User == stored.User && incoming.Container == stored.Container
            && incoming.TrustServerCertificate == stored.TrustServerCertificate)
            incoming.Password = stored.Password;
        foreach (var t in incoming.Targets)
        {
            // Kennwort und Fingerabdruck nur für denselben Server und dasselbe Konto übernehmen – nie an einen neuen Server.
            var old = stored.Targets.FirstOrDefault(o => o.Kind == t.Kind && o.Host == t.Host && o.Port == t.Port && o.User == t.User);
            if (t.Password.Length == 0 && old is not null) t.Password = old.Password;
            t.Fingerprint = old is null || t.ResetFingerprint ? "" : old.Fingerprint;
            t.ResetFingerprint = false;
        }
        return incoming;
    }

    /// <summary>Kopie ohne Kennwörter für die Oberfläche.</summary>
    public BackupJob ForDisplay() => new()
    {
        Id = Id, Name = Name, Enabled = Enabled, Kind = Kind, Host = Host, Port = Port, Database = Database, User = User,
        Container = Container, ServerBackupDir = ServerBackupDir, TrustServerCertificate = TrustServerCertificate,
        Times = [.. Times], Keep = Keep, Report = Report, HasPassword = Password.Length > 0,
        Targets = [.. Targets.Select(t => new BackupTarget
        {
            Kind = t.Kind, Path = t.Path, Host = t.Host, Port = t.Port, User = t.User, FtpMode = t.FtpMode,
            Fingerprint = t.Fingerprint, HasPassword = t.Password.Length > 0,
        })],
    };
}

/// <summary>Alle Einstellungen des Dienstes (eine Datei, nur für root bzw. Administratoren lesbar).</summary>
public sealed class BackupSettings
{
    public int WebPort { get; set; } = 8765;
    public List<BackupJob> Jobs { get; set; } = [];
}

/// <summary>Ein Lauf (für den Verlauf in der Oberfläche).</summary>
public sealed record RunRecord(string JobId, string Job, DateTimeOffset Started, DateTimeOffset Finished, bool Ok, string Message, long Size);

/// <summary>Zustand für die Oberfläche.</summary>
public sealed record JobView(BackupJob Job, DateTimeOffset? NextRun, RunRecord? LastRun, bool Running);

public sealed record StateView(string Version, string Host, List<JobView> Jobs, List<RunRecord> History);

public sealed record SaveResult(bool Ok, List<string> Problems, string? Id);

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(BackupSettings))]
[JsonSerializable(typeof(BackupJob))]
[JsonSerializable(typeof(List<RunRecord>))]
[JsonSerializable(typeof(StateView))]
[JsonSerializable(typeof(SaveResult))]
[JsonSerializable(typeof(AccountRequest))]
[JsonSerializable(typeof(AccountResult))]
[JsonSerializable(typeof(CheckResult))]
internal sealed partial class BackupJson : JsonSerializerContext;
