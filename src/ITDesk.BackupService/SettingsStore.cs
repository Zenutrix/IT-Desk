using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace ITDesk.BackupService;

/// <summary>
/// Einstellungen, Verlauf und Zugangsschlüssel im Einstellungsordner: Linux /etc/itdesk-backup (0700, root),
/// Windows %ProgramData%\IT-Desk Backup (nur SYSTEM und Administratoren). Darin stehen Kennwörter für Datenbank und Ziele,
/// deshalb darf niemand sonst den Ordner lesen. Für Tests: ITDESK_BACKUP_DIR.
/// </summary>
public sealed class SettingsStore
{
    private readonly object _lock = new();
    private readonly string _settingsPath;
    private readonly string _historyPath;
    private BackupSettings _settings;
    private List<RunRecord> _history;

    public SettingsStore(string? directory = null)
    {
        Directory = directory ?? DefaultDirectory();
        System.IO.Directory.CreateDirectory(Directory);
        // Eigener Ordner (ITDESK_BACKUP_DIR, z. B. für Tests) bleibt, wie er ist: Sonst sperrte sich ein normaler Benutzer aus.
        if (directory is null && Environment.GetEnvironmentVariable("ITDESK_BACKUP_DIR") is not { Length: > 0 })
        {
            Protect(Directory);
            // Unter Windows darf jeder Benutzer ProgramData-Ordner vorab anlegen und dort z. B. einen eigenen Zugangsschlüssel
            // oder Aufträge ablegen. Der Dienst läuft als SYSTEM und übernimmt so etwas nie.
            if (OperatingSystem.IsWindows() && ForeignOwnedEntries(Directory) is { Count: > 0 } foreign)
                throw new UnauthorizedAccessException(
                    $"Im Einstellungsordner {Directory} liegen Dateien, die nicht von Administratoren stammen ({string.Join(", ", foreign)}). " +
                    "Aus Sicherheitsgründen startet der Dienst so nicht. Prüf die Dateien und lösch sie, dann den Dienst neu starten.");
        }
        _settingsPath = Path.Combine(Directory, "settings.json");
        _historyPath = Path.Combine(Directory, "history.json");
        _settings = Read(_settingsPath, BackupJson.Default.BackupSettings) ?? new BackupSettings();
        _history = Read(_historyPath, BackupJson.Default.ListRunRecord) ?? [];
        // Aufträge einer älteren Version: das alte Namensschema einmal festhalten, ab jetzt Dateinamen mit ID.
        var upgraded = false;
        foreach (var job in _settings.Jobs.Where(j => !j.FilesById))
        {
            job.LegacyPrefix = BackupFiles.Prefix(job.Name);
            job.FilesById = true;
            upgraded = true;
        }
        if (upgraded) Persist();
        var tokenPath = Path.Combine(Directory, "token");
        if (!File.Exists(tokenPath)) WriteSecure(tokenPath, AccessGuard.NewToken());
        Token = File.ReadAllText(tokenPath).Trim();
    }

    public string Directory { get; }
    public string Token { get; }

    public static string DefaultDirectory() =>
        Environment.GetEnvironmentVariable("ITDESK_BACKUP_DIR") is { Length: > 0 } dir ? dir
        : OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "IT-Desk Backup")
            : "/etc/itdesk-backup";

    public BackupSettings Snapshot()
    {
        lock (_lock) return Clone(_settings);
    }

    public BackupJob? Find(string id)
    {
        lock (_lock) return _settings.Jobs.FirstOrDefault(j => j.Id == id) is { } j ? Clone(j) : null;
    }

    public SaveResult Save(BackupJob incoming)
    {
        lock (_lock)
        {
            var stored = _settings.Jobs.FirstOrDefault(j => j.Id == incoming.Id);
            var job = BackupJob.MergeSecrets(incoming, stored);
            // Zuordnung der Dateien bestimmt nur der Dienst, nie die Oberfläche.
            job.FilesById = true;
            job.LegacyPrefix = stored?.LegacyPrefix;
            job.HasPassword = false;
            foreach (var t in job.Targets) t.HasPassword = false;
            if (BackupSchedule.TryParseTimes(string.Join(',', job.Times), out var times)) job.Times = times;
            var problems = job.Validate();
            // Gleiche Dateinamen hieße: gemeinsame Aufbewahrung, ein Auftrag löscht die Sicherungen des anderen.
            if (_settings.Jobs.FirstOrDefault(j => j.Id != job.Id && BackupFiles.Prefix(j.Name) == BackupFiles.Prefix(job.Name)) is { } clash)
                problems.Add($"Der Auftrag „{clash.Name}“ ergibt dieselben Dateinamen ({BackupFiles.Prefix(job.Name)}…). Wähle einen anderen Namen.");
            if (problems.Count > 0) return new SaveResult(false, problems, null);
            if (stored is null)
            {
                job.Id = Guid.NewGuid().ToString("N")[..12];
                _settings.Jobs.Add(job);
            }
            else _settings.Jobs[_settings.Jobs.IndexOf(stored)] = job;
            Persist();
            return new SaveResult(true, [], job.Id);
        }
    }

    public bool Delete(string id)
    {
        lock (_lock)
        {
            var removed = _settings.Jobs.RemoveAll(j => j.Id == id) > 0;
            if (removed) Persist();
            return removed;
        }
    }

    /// <summary>Beim ersten Verbinden gelernter Fingerabdruck eines Ziels.</summary>
    public void RememberFingerprint(string jobId, int targetIndex, string fingerprint)
    {
        lock (_lock)
        {
            if (_settings.Jobs.FirstOrDefault(j => j.Id == jobId) is not { } job || targetIndex >= job.Targets.Count) return;
            job.Targets[targetIndex].Fingerprint = fingerprint;
            Persist();
        }
    }

    public List<RunRecord> History()
    {
        lock (_lock) return [.. _history];
    }

    public void AddHistory(RunRecord record)
    {
        lock (_lock)
        {
            _history.Insert(0, record);
            if (_history.Count > 200) _history.RemoveRange(200, _history.Count - 200);
            WriteSecure(_historyPath, JsonSerializer.Serialize(_history, BackupJson.Default.ListRunRecord));
        }
    }

    private void Persist() => WriteSecure(_settingsPath, JsonSerializer.Serialize(_settings, BackupJson.Default.BackupSettings));

    private static T? Read<T>(string path, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) where T : class
    {
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize(File.ReadAllText(path), type); }
        catch (JsonException)
        {
            // Beschädigt: beiseitelegen statt still zu überschreiben.
            File.Move(path, path + ".kaputt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture), true);
            return null;
        }
    }

    private static BackupSettings Clone(BackupSettings s) =>
        JsonSerializer.Deserialize(JsonSerializer.Serialize(s, BackupJson.Default.BackupSettings), BackupJson.Default.BackupSettings)!;

    private static BackupJob Clone(BackupJob j) =>
        JsonSerializer.Deserialize(JsonSerializer.Serialize(j, BackupJson.Default.BackupJob), BackupJson.Default.BackupJob)!;

    /// <summary>Atomar schreiben, unter Unix nur für den Besitzer lesbar.</summary>
    private static void WriteSecure(string path, string content)
    {
        var tmp = path + ".tmp";
        if (!OperatingSystem.IsWindows())
        {
            using var fs = new FileStream(tmp, new FileStreamOptions
            {
                Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
            using var w = new StreamWriter(fs);
            w.Write(content);
        }
        else File.WriteAllText(tmp, content);
        File.Move(tmp, path, overwrite: true);
    }

    private static void Protect(string directory)
    {
        if (OperatingSystem.IsWindows()) ProtectWindows(directory);
        else File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>
    /// Ordner und Dateien im Einstellungsordner, deren Besitzer weder SYSTEM noch die Administratoren sind (Windows).
    /// Name „.“ steht für den Ordner selbst.
    /// </summary>
    public static List<string> ForeignOwnedEntries(string directory)
    {
        var foreign = new List<string>();
        if (!OperatingSystem.IsWindows()) return foreign;
        if (!IsTrustedOwner(new DirectoryInfo(directory).GetAccessControl().GetOwner(typeof(SecurityIdentifier)))) foreign.Add(".");
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
            if (!IsTrustedOwner(file.GetAccessControl().GetOwner(typeof(SecurityIdentifier)))) foreign.Add(file.Name);
        return foreign;
    }

    [SupportedOSPlatform("windows")]
    private static bool IsTrustedOwner(IdentityReference? owner) =>
        owner is SecurityIdentifier sid
        && (sid.IsWellKnown(WellKnownSidType.LocalSystemSid) || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));

    [SupportedOSPlatform("windows")]
    private static void ProtectWindows(string directory)
    {
        // Nur SYSTEM und Administratoren; geerbte Rechte (z. B. „Benutzer: Lesen“ auf ProgramData) entfernen.
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in (WellKnownSidType[])[WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid])
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        // Besitzer: Administratoren. Hatte ein normaler Benutzer den Ordner vorab angelegt, könnte er sonst die Rechte zurückdrehen.
        acl.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        // Kein Abfangen: Ohne diesen Schutz lägen Kennwörter und Zugangsschlüssel offen. Dann lieber nicht starten.
        new DirectoryInfo(directory).SetAccessControl(acl);
    }
}
