namespace ITDesk.Core;

/// <summary>Art einer Sitzung. Neue Protokolle werden hier ergänzt.</summary>
public enum ConnectionType
{
    Rdp = 0,
    Ssh = 1,
    Web = 2,
}

public static class ConnectionTypeInfo
{
    public static string DisplayName(ConnectionType t) => t switch
    {
        ConnectionType.Rdp => "RDP",
        ConnectionType.Ssh => "SSH",
        ConnectionType.Web => "Web",
        _ => t.ToString(),
    };

    public static int? DefaultPort(ConnectionType t) => t switch
    {
        ConnectionType.Rdp => 3389,
        ConnectionType.Ssh => 22,
        _ => null,
    };
}

/// <summary>Gemeinsame Metadaten für Ordner und Einträge (Versionierung für den späteren Sync).</summary>
public abstract class ItemBase
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public string Name { get; set; } = "";
    public long Version { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string? UpdatedBy { get; set; }
}

public sealed class Folder : ItemBase
{
    public Guid? ParentId { get; set; }

    public Folder Clone() => (Folder)MemberwiseClone();
}

/// <summary>Eine Sitzung (RDP/SSH/Web). Das Passwort wird separat verschlüsselt gespeichert.</summary>
public sealed class Entry : ItemBase
{
    public Guid? FolderId { get; set; }
    public ConnectionType Type { get; set; }
    public string? Host { get; set; }
    public int? Port { get; set; }
    public string? Username { get; set; }
    public string? Domain { get; set; }
    public string? Url { get; set; }
    public string? Description { get; set; }
    public string? Notes { get; set; }
    public bool IsFavorite { get; set; }

    /// <summary>True, wenn für den Eintrag ein Passwort hinterlegt ist (der Wert selbst wird nur bei Bedarf entschlüsselt).</summary>
    public bool HasPassword { get; set; }

    public Entry Clone() => (Entry)MemberwiseClone();

    /// <summary>Host bzw. URL zur Anzeige.</summary>
    public string? Target => Type == ConnectionType.Web ? Url : Host;
}

/// <summary>Was beim Speichern eines Eintrags mit dem Passwort passieren soll.</summary>
public readonly record struct PasswordChange(PasswordChangeKind Kind, string? Value = null)
{
    public static PasswordChange Keep => new(PasswordChangeKind.Keep);
    public static PasswordChange Clear => new(PasswordChangeKind.Clear);
    public static PasswordChange Set(string value) => new(PasswordChangeKind.Set, value);
}

public enum PasswordChangeKind { Keep, Set, Clear }
