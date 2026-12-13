using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using ITDesk.Core;
using ITDesk.Crypto;

namespace ITDesk.Data.Common;

/// <summary>
/// Wandelt Ordner, Sitzungen und Bibliotheksobjekte in verschlüsselte Datensätze um und zurück.
/// Gemeinsam für die <c>.itdesk</c>-Datei und Server-Datenquellen, damit beide exakt dasselbe Format nutzen.
/// Jeder Datensatz ist über den „Zweck“ (Associated Data) an Art und ID gebunden.
/// </summary>
public sealed class RecordCodec(Vault vault, string user)
{
    public const string KindSshKey = "sshkey";
    public const string KindHighlight = "highlight";
    public const string KindAttachment = "attachment";
    public const int MaxRules = 200;
    public const int MaxPatternLength = 500;

    public Vault Vault { get; } = vault;
    public string User { get; } = user;

    // ---- Zwecke (Associated Data) ----
    public static string FolderPurpose(Guid id) => $"folder:{id}";
    public static string EntryPurpose(Guid id) => $"entry:{id}";
    public static string SecretPurpose(Guid id) => $"secret:{id}";
    public static string OtpPurpose(Guid id) => $"otp:{id}";
    public static string ObjectPurpose(string kind, Guid id) => $"{kind}:{id}";
    public static string ObjectSecretPurpose(string kind, Guid id) => $"{kind}-secret:{id}";
    public static string GroupPurpose(Guid id) => $"group:{id}";

    /// <summary>Name einer Benutzergruppe (Team-Server) – verschlüsselt, der Server kennt nur ID und Mitglieder.</summary>
    public byte[] EncodeGroupName(Guid id, string name) => Vault.EncryptString(name, GroupPurpose(id));

    public string DecodeGroupName(Guid id, byte[] blob) => Vault.DecryptString(blob, GroupPurpose(id));

    /// <summary>Version erhöhen, Zeitstempel und Bearbeiter setzen (vor dem Speichern).</summary>
    public void Touch(ItemBase item)
    {
        var now = DateTimeOffset.UtcNow;
        if (item.Version == 0)
        {
            item.CreatedAt = now;
            item.CreatedBy ??= User;
        }
        item.Version++;
        item.UpdatedAt = now;
        item.UpdatedBy = User;
    }

    // ───────────── Ordner ─────────────

    public byte[] EncodeFolder(Folder folder)
    {
        if (string.IsNullOrWhiteSpace(folder.Name)) throw new ArgumentException("Der Ordner braucht einen Namen.");
        if (folder.ParentId == folder.Id) throw new ArgumentException("Ein Ordner kann nicht in sich selbst liegen.");
        return Serialize(new FolderPayload
        {
            Extra = Unknown(folder.UnknownFields, PayloadJsonContext.Default.FolderPayload),
            Name = folder.Name.Trim(),
            CreatedAt = folder.CreatedAt,
            CreatedBy = folder.CreatedBy,
            UpdatedBy = folder.UpdatedBy,
            Icon = Key(folder.Icon),
            Color = Key(folder.Color),
            SortOrder = folder.SortOrder,
            HighlightMode = folder.HighlightMode,
            HighlightSetId = folder.HighlightMode == HighlightMode.Set ? folder.HighlightSetId : null,
        }, PayloadJsonContext.Default.FolderPayload, FolderPurpose(folder.Id));
    }

    public Folder DecodeFolder(Guid id, Guid? parentId, long version, DateTimeOffset updatedAt, byte[] data)
    {
        var p = Deserialize(Vault.Decrypt(data, FolderPurpose(id)), PayloadJsonContext.Default.FolderPayload);
        return new Folder
        {
            UnknownFields = p.Extra,
            Id = id, ParentId = parentId, Version = version, UpdatedAt = updatedAt,
            Name = p.Name, CreatedAt = p.CreatedAt, CreatedBy = p.CreatedBy, UpdatedBy = p.UpdatedBy,
            Icon = p.Icon, Color = p.Color, SortOrder = p.SortOrder,
            HighlightMode = p.HighlightMode, HighlightSetId = p.HighlightSetId,
        };
    }

    // ───────────── Sitzungen ─────────────

    public byte[] EncodeEntry(Entry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Name)) throw new ArgumentException("Die Sitzung braucht einen Namen.");
        if (entry.JumpHostId == entry.Id) throw new ArgumentException("Eine Sitzung kann nicht ihr eigener Jump-Host sein.");
        return Serialize(new EntryPayload
        {
            Extra = Unknown(entry.UnknownFields, PayloadJsonContext.Default.EntryPayload),
            Name = entry.Name.Trim(),
            Type = entry.Type,
            Host = Clean(entry.Host),
            Port = entry.Port,
            Username = Clean(entry.Username),
            Domain = Clean(entry.Domain),
            Url = Clean(entry.Url),
            Description = Clean(entry.Description),
            Notes = string.IsNullOrWhiteSpace(entry.Notes) ? null : entry.Notes,
            IsFavorite = entry.IsFavorite,
            IconImage = entry.IconImage is { Length: > 0 and <= Entry.MaxIconImageBytes } img ? Convert.ToBase64String(img) : null,
            CreatedAt = entry.CreatedAt,
            CreatedBy = entry.CreatedBy,
            UpdatedBy = entry.UpdatedBy,
            Icon = Key(entry.Icon),
            Color = Key(entry.Color),
            SortOrder = entry.SortOrder,
            RdpExternal = entry.Type == ConnectionType.Rdp && entry.RdpExternal,
            RdpGateway = entry.Type == ConnectionType.Rdp ? Clean(entry.RdpGateway) : null,
            RdpGatewayUsername = entry.Type == ConnectionType.Rdp ? Clean(entry.RdpGatewayUsername) : null,
            RdpAudio = entry.Type == ConnectionType.Rdp ? entry.RdpAudio : RdpAudioMode.Local,
            RdpRedirectDrives = entry.Type == ConnectionType.Rdp && entry.RdpRedirectDrives,
            RdpRedirectPrinters = entry.Type == ConnectionType.Rdp && entry.RdpRedirectPrinters,
            RdpRedirectSmartCards = entry.Type == ConnectionType.Rdp && entry.RdpRedirectSmartCards,
            RdpMultiMonitor = entry.Type == ConnectionType.Rdp && entry.RdpMultiMonitor,
            RdpSystemKeys = entry.Type == ConnectionType.Rdp && entry.RdpSystemKeys,
            SshKeyId = entry.SshKeyId,
            JumpHostId = entry.JumpHostId,
            UseAgent = entry.UseAgent,
            PortForwards = entry.PortForwards is { Count: > 0 } pf ? pf.Where(IsValid).Take(50).ToList() : null,
            HighlightMode = entry.HighlightMode,
            HighlightSetId = entry.HighlightMode == HighlightMode.Set ? entry.HighlightSetId : null,
            SshExtras = entry.Type == ConnectionType.Ssh ? CleanSshExtras(entry.SshExtras, entry.Id) : null,
            TerminalOverride = entry.TerminalOverride is { IsEmpty: false } t ? t : null,
            Options = EntryOptions.Sanitize(entry.Options),
        }, PayloadJsonContext.Default.EntryPayload, EntryPurpose(entry.Id));
    }

    public Entry DecodeEntry(Guid id, Guid? folderId, long version, DateTimeOffset updatedAt, byte[] data, bool hasPassword, bool hasOtp)
    {
        var p = Deserialize(Vault.Decrypt(data, EntryPurpose(id)), PayloadJsonContext.Default.EntryPayload);
        return new Entry
        {
            UnknownFields = p.Extra,
            Id = id, FolderId = folderId, Version = version, UpdatedAt = updatedAt,
            HasPassword = hasPassword, HasOtp = hasOtp,
            Name = p.Name, Type = p.Type, Host = p.Host, Port = p.Port, Username = p.Username, Domain = p.Domain,
            Url = p.Url, Description = p.Description, Notes = p.Notes, IsFavorite = p.IsFavorite,
            IconImage = DecodeImage(p.IconImage),
            CreatedAt = p.CreatedAt, CreatedBy = p.CreatedBy, UpdatedBy = p.UpdatedBy,
            Icon = p.Icon, Color = p.Color, SortOrder = p.SortOrder,
            RdpExternal = p.RdpExternal,
            RdpGateway = p.RdpGateway,
            RdpGatewayUsername = p.RdpGatewayUsername,
            RdpAudio = Enum.IsDefined(p.RdpAudio) ? p.RdpAudio : RdpAudioMode.Local,
            RdpRedirectDrives = p.RdpRedirectDrives,
            RdpRedirectPrinters = p.RdpRedirectPrinters,
            RdpRedirectSmartCards = p.RdpRedirectSmartCards,
            RdpMultiMonitor = p.RdpMultiMonitor,
            RdpSystemKeys = p.RdpSystemKeys,
            SshKeyId = p.SshKeyId,
            JumpHostId = p.JumpHostId == id ? null : p.JumpHostId,
            UseAgent = p.UseAgent,
            PortForwards = p.PortForwards ?? [],
            HighlightMode = p.HighlightMode,
            HighlightSetId = p.HighlightSetId,
            SshExtras = p.SshExtras,
            TerminalOverride = p.TerminalOverride,
            Options = EntryOptions.Sanitize(p.Options) ?? [],
        };
    }

    /// <summary>Leere Angaben weglassen, Selbstverweise entfernen, Anzahl begrenzen.</summary>
    private static SshExtras? CleanSshExtras(SshExtras? x, Guid self)
    {
        if (x is null) return null;
        var c = new SshExtras
        {
            KeyFilePath = string.IsNullOrWhiteSpace(x.KeyFilePath) ? null : x.KeyFilePath.Trim(),
            AllowLegacyAlgorithms = x.AllowLegacyAlgorithms,
            JumpHops = [.. x.JumpHops
                .Where(h => h.EntryId is { } id ? id != self : !string.IsNullOrWhiteSpace(h.Target))
                .Select(h => new JumpHop { EntryId = h.EntryId, Target = h.EntryId is null ? h.Target!.Trim() : null })
                .Take(JumpChain.MaxHops)],
        };
        return c.IsEmpty ? null : c;
    }

    /// <summary>Passwort bzw. OTP verschlüsseln; null bei „entfernen“/leer.</summary>
    public byte[]? EncodeSecret(Guid entryId, string? value) =>
        string.IsNullOrEmpty(value) ? null : Vault.EncryptString(value, SecretPurpose(entryId));

    public string DecodeSecret(Guid entryId, byte[] blob) => Vault.DecryptString(blob, SecretPurpose(entryId));

    public byte[]? EncodeOtp(Guid entryId, string? value) =>
        string.IsNullOrEmpty(value) ? null : Vault.EncryptString(value, OtpPurpose(entryId));

    public string DecodeOtp(Guid entryId, byte[] blob) => Vault.DecryptString(blob, OtpPurpose(entryId));

    /// <summary>Nach dem Speichern: HasPassword/HasOtp am Objekt nachführen.</summary>
    public static void ApplySecretFlags(Entry entry, PasswordChange password, PasswordChange otp)
    {
        if (password.Kind == PasswordChangeKind.Set) entry.HasPassword = !string.IsNullOrEmpty(password.Value);
        else if (password.Kind == PasswordChangeKind.Clear) entry.HasPassword = false;
        if (otp.Kind == PasswordChangeKind.Set) entry.HasOtp = !string.IsNullOrEmpty(otp.Value);
        else if (otp.Kind == PasswordChangeKind.Clear) entry.HasOtp = false;
    }

    // ───────────── SSH-Schlüssel ─────────────

    public byte[] EncodeSshKey(SshKey key)
    {
        if (string.IsNullOrWhiteSpace(key.Name)) throw new ArgumentException("Der Schlüssel braucht einen Namen.");
        return Serialize(new SshKeyPayload
        {
            Extra = Unknown(key.UnknownFields, PayloadJsonContext.Default.SshKeyPayload),
            Name = key.Name.Trim(), KeyType = key.KeyType, Fingerprint = key.Fingerprint, PublicKey = key.PublicKey,
            Comment = Clean(key.Comment), HasPassphrase = key.HasPassphrase,
            CreatedAt = key.CreatedAt, CreatedBy = key.CreatedBy, UpdatedBy = key.UpdatedBy,
        }, PayloadJsonContext.Default.SshKeyPayload, ObjectPurpose(KindSshKey, key.Id));
    }

    public SshKey DecodeSshKey(Guid id, long version, DateTimeOffset updatedAt, byte[] data, bool hasSecret)
    {
        var p = Deserialize(Vault.Decrypt(data, ObjectPurpose(KindSshKey, id)), PayloadJsonContext.Default.SshKeyPayload);
        return new SshKey
        {
            UnknownFields = p.Extra,
            Id = id, Version = version, UpdatedAt = updatedAt,
            Name = p.Name, KeyType = p.KeyType, Fingerprint = p.Fingerprint, PublicKey = p.PublicKey, Comment = p.Comment,
            HasPassphrase = p.HasPassphrase && hasSecret,
            CreatedAt = p.CreatedAt, CreatedBy = p.CreatedBy, UpdatedBy = p.UpdatedBy,
        };
    }

    public byte[] EncodeSshKeySecret(Guid keyId, SshKeySecret secret) =>
        Serialize(new SshKeySecretPayload { PrivateKey = secret.PrivateKey, Passphrase = secret.Passphrase },
            PayloadJsonContext.Default.SshKeySecretPayload, ObjectSecretPurpose(KindSshKey, keyId));

    public SshKeySecret DecodeSshKeySecret(Guid keyId, byte[] blob)
    {
        var p = Deserialize(Vault.Decrypt(blob, ObjectSecretPurpose(KindSshKey, keyId)), PayloadJsonContext.Default.SshKeySecretPayload);
        return new SshKeySecret(p.PrivateKey, p.Passphrase);
    }

    // ───────────── Anhänge ─────────────

    /// <summary>Name prüfen und säubern (nur Dateiname, keine Pfade oder Steuerzeichen).</summary>
    public static string CleanAttachmentName(string? name)
    {
        var n = Path.GetFileName((name ?? "").Replace('\\', '/').Split('/')[^1]).Trim();
        n = new string(n.Where(c => !char.IsControl(c)).ToArray());
        if (n.Length == 0 || n is "." or "..") throw new ArgumentException("Der Anhang braucht einen Dateinamen.");
        return n.Length > 200 ? n[..200] : n;
    }

    public byte[] EncodeAttachment(Attachment a) =>
        Serialize(new AttachmentPayload
        {
            Extra = Unknown(a.UnknownFields, PayloadJsonContext.Default.AttachmentPayload),
            Name = CleanAttachmentName(a.Name), EntryId = a.EntryId, Size = a.Size,
            CreatedAt = a.CreatedAt, CreatedBy = a.CreatedBy, UpdatedBy = a.UpdatedBy,
        }, PayloadJsonContext.Default.AttachmentPayload, ObjectPurpose(KindAttachment, a.Id));

    public Attachment DecodeAttachment(Guid id, long version, DateTimeOffset updatedAt, byte[] data)
    {
        var p = Deserialize(Vault.Decrypt(data, ObjectPurpose(KindAttachment, id)), PayloadJsonContext.Default.AttachmentPayload);
        return new Attachment
        {
            UnknownFields = p.Extra,
            Id = id, Version = version, UpdatedAt = updatedAt,
            Name = p.Name, EntryId = p.EntryId, Size = p.Size,
            CreatedAt = p.CreatedAt, CreatedBy = p.CreatedBy, UpdatedBy = p.UpdatedBy,
        };
    }

    public byte[] EncodeAttachmentContent(Guid id, ReadOnlySpan<byte> content) => Vault.Encrypt(content, ObjectSecretPurpose(KindAttachment, id));

    public byte[] DecodeAttachmentContent(Guid id, byte[] blob) => Vault.Decrypt(blob, ObjectSecretPurpose(KindAttachment, id));

    /// <summary>Gemeinsame Prüfung vor dem Speichern (Datei und Server).</summary>
    public static void ValidateAttachment(Attachment a, byte[]? content, bool exists)
    {
        a.Name = CleanAttachmentName(a.Name);
        if (content is null && !exists) throw new ArgumentException("Für einen neuen Anhang fehlt der Inhalt.");
        if (content is not null)
        {
            if (content.Length > Attachment.MaxBytes)
                throw new ArgumentException($"Der Anhang ist zu groß ({content.Length / 1024 / 1024} MB). Erlaubt sind höchstens {Attachment.MaxBytes / 1024 / 1024} MB.");
            a.Size = content.Length;
        }
    }

    // ───────────── Hervorhebungsregeln ─────────────

    public byte[] EncodeHighlightSet(HighlightSet set)
    {
        if (string.IsNullOrWhiteSpace(set.Name)) throw new ArgumentException("Das Regelset braucht einen Namen.");
        set.Rules = SanitizeRules(set.Rules);
        return Serialize(new HighlightSetPayload
        {
            Extra = Unknown(set.UnknownFields, PayloadJsonContext.Default.HighlightSetPayload),
            Name = set.Name.Trim(), IsDefault = set.IsDefault, Rules = set.Rules,
            CreatedAt = set.CreatedAt, CreatedBy = set.CreatedBy, UpdatedBy = set.UpdatedBy,
        }, PayloadJsonContext.Default.HighlightSetPayload, ObjectPurpose(KindHighlight, set.Id));
    }

    public HighlightSet DecodeHighlightSet(Guid id, long version, DateTimeOffset updatedAt, byte[] data)
    {
        var p = Deserialize(Vault.Decrypt(data, ObjectPurpose(KindHighlight, id)), PayloadJsonContext.Default.HighlightSetPayload);
        return new HighlightSet
        {
            UnknownFields = p.Extra,
            Id = id, Version = version, UpdatedAt = updatedAt,
            Name = p.Name, IsDefault = p.IsDefault, Rules = SanitizeRules(p.Rules),
            CreatedAt = p.CreatedAt, CreatedBy = p.CreatedBy, UpdatedBy = p.UpdatedBy,
        };
    }

    // ───────────── Schlüsselwechsel ─────────────

    /// <summary>
    /// Verschlüsselten Datensatz unter einen neuen Tresor umschlüsseln (Schlüsselwechsel, z. B. nach Entfernen eines Benutzers).
    /// Der Inhalt wird nicht interpretiert, nur entschlüsselt und neu verschlüsselt.
    /// </summary>
    public static byte[] Reencrypt(Vault from, Vault to, byte[] blob, string purpose)
    {
        var plain = from.Decrypt(blob, purpose);
        try { return to.Encrypt(plain, purpose); }
        finally { Array.Clear(plain); }
    }

    // ───────────── Hilfsfunktionen ─────────────

    public static List<HighlightRule> SanitizeRules(List<HighlightRule>? rules) =>
        (rules ?? []).Where(r => !string.IsNullOrWhiteSpace(r.Pattern) && r.Pattern.Length <= MaxPatternLength)
            .Take(MaxRules)
            .Select(r =>
            {
                r.Foreground = HexColor(r.Foreground);
                r.Background = HexColor(r.Background);
                return r;
            })
            .ToList();

    /// <summary>Nur „#RRGGBB“ zulassen.</summary>
    private static string? HexColor(string? s) =>
        s is { Length: 7 } && s[0] == '#' && s.Skip(1).All(char.IsAsciiHexDigit) ? s.ToUpperInvariant() : null;

    private static bool IsValid(PortForward p) =>
        p.ListenPort is > 0 and <= 65535
        && (p.Kind == PortForwardKind.Dynamic || (!string.IsNullOrWhiteSpace(p.TargetHost) && p.TargetPort is > 0 and <= 65535));

    private byte[] Serialize<T>(T value, JsonTypeInfo<T> info, string purpose)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(value, info);
        try { return Vault.Encrypt(json, purpose); }
        finally { Array.Clear(json); }
    }

    private static T Deserialize<T>(byte[] json, JsonTypeInfo<T> info)
    {
        try { return JsonSerializer.Deserialize(json, info) ?? throw new InvalidDataSourceException("Leerer Datensatz."); }
        finally { Array.Clear(json); }
    }

    private static byte[]? DecodeImage(string? base64)
    {
        if (string.IsNullOrEmpty(base64) || base64.Length > Entry.MaxIconImageBytes * 4 / 3 + 4) return null;
        try { return Convert.FromBase64String(base64); }
        catch (FormatException) { return null; }
    }

    /// <summary>Symbol-/Farbschlüssel: kurz und nur aus einfachen Zeichen, sonst Standard.</summary>
    private static string? Key(string? s) =>
        string.IsNullOrWhiteSpace(s) || s.Length > 32 || !s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? null : s;

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Unbekannte Felder einer neueren Version zum Mitschreiben übernehmen (Kopie, damit das Modell unverändert bleibt).</summary>
    /// Namen bekannter Felder werden entfernt, damit ein unbekanntes Feld nie ein bekanntes überschreibt.
    private static Dictionary<string, JsonElement>? Unknown<T>(IReadOnlyDictionary<string, JsonElement>? fields, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info)
    {
        if (fields is not { Count: > 0 }) return null;
        var extra = new Dictionary<string, JsonElement>(fields);
        foreach (var known in info.Properties) extra.Remove(known.Name);
        return extra.Count == 0 ? null : extra;
    }
}
