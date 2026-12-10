namespace ITDesk.Core;

/// <summary>
/// Dokument an einer Sitzung (Handbuch, Konfiguration, Netzplan …). Name und Größe liegen verschlüsselt in den Metadaten,
/// der Inhalt getrennt verschlüsselt; er wird erst beim Öffnen oder Speichern entschlüsselt.
/// </summary>
public sealed class Attachment : ItemBase
{
    /// <summary>Obergrenze je Anhang: Jede lokale Kopie einer Team-Datenbank hält alle Anhänge.</summary>
    public const int MaxBytes = 10 * 1024 * 1024;

    public Guid EntryId { get; set; }

    /// <summary>Größe des Inhalts in Bytes.</summary>
    public long Size { get; set; }
}

/// <summary>
/// SSH-Schlüssel in der Datenquelle: von allen Benutzern der Datei/Datenbank nutzbar.
/// Der private Schlüssel und die Passphrase liegen getrennt verschlüsselt und werden erst beim Verbinden entschlüsselt.
/// </summary>
public sealed class SshKey : ItemBase
{
    /// <summary>Schlüsseltyp, z. B. „ssh-ed25519“.</summary>
    public string KeyType { get; set; } = "";

    /// <summary>„SHA256:…“ des öffentlichen Schlüssels.</summary>
    public string Fingerprint { get; set; } = "";

    /// <summary>Öffentlicher Schlüssel im authorized_keys-Format.</summary>
    public string PublicKey { get; set; } = "";

    public string? Comment { get; set; }

    public bool HasPassphrase { get; set; }

    /// <summary>
    /// Nur Server-Datenquellen: Ordner, dessen Berechtigungen für den Schlüssel gelten (wer den Ordner nicht sehen darf, sieht
    /// den Schlüssel nicht). <c>null</c>: für alle Benutzer der Datenquelle. Wie die Ordnerstruktur unverschlüsselt gespeichert.
    /// </summary>
    public Guid? FolderId { get; set; }

    public SshKey Clone() => (SshKey)MemberwiseClone();
}

/// <summary>Geheimer Teil eines SSH-Schlüssels (nie im Klartext gespeichert).</summary>
public sealed record SshKeySecret(string PrivateKey, string? Passphrase);

/// <summary>Port-Weiterleitung einer SSH-Sitzung.</summary>
public sealed class PortForward
{
    /// <summary>Lokal = -L (lokaler Port → Ziel hinter dem Server), Remote = -R, Dynamic = -D (SOCKS).</summary>
    public PortForwardKind Kind { get; set; } = PortForwardKind.Local;
    public string BindAddress { get; set; } = "127.0.0.1";
    public int ListenPort { get; set; }
    public string? TargetHost { get; set; }
    public int? TargetPort { get; set; }

    public PortForward Clone() => (PortForward)MemberwiseClone();

    public override string ToString() => Kind switch
    {
        PortForwardKind.Dynamic => $"SOCKS {BindAddress}:{ListenPort}",
        PortForwardKind.Remote => $"Server :{ListenPort} → {TargetHost}:{TargetPort}",
        _ => $"{BindAddress}:{ListenPort} → {TargetHost}:{TargetPort}",
    };
}

public enum PortForwardKind { Local, Remote, Dynamic }

/// <summary>Welche Regeln zur Syntax-Hervorhebung eine SSH-Sitzung verwendet.</summary>
public enum HighlightMode
{
    /// <summary>Das als Standard markierte Regelset (falls vorhanden).</summary>
    Default = 0,
    /// <summary>Keine Hervorhebung.</summary>
    Off = 1,
    /// <summary>Ein bestimmtes Regelset (<see cref="Entry.HighlightSetId"/>).</summary>
    Set = 2,
}

/// <summary>Benanntes Regelset für die Syntax-Hervorhebung im Terminal.</summary>
public sealed class HighlightSet : ItemBase
{
    /// <summary>Gilt für alle SSH-Sitzungen, die nichts anderes festlegen.</summary>
    public bool IsDefault { get; set; }

    /// <summary>True = nur für diesen Benutzer (lokal gespeichert), false = in der Datenquelle für alle.</summary>
    public bool IsPersonal { get; set; }

    public List<HighlightRule> Rules { get; set; } = [];

    public HighlightSet Clone()
    {
        var c = (HighlightSet)MemberwiseClone();
        c.Rules = Rules.ConvertAll(r => r.Clone());
        return c;
    }
}

/// <summary>Eine Regel: Text (Wort oder regulärer Ausdruck) → Farbe/Fettdruck.</summary>
public sealed class HighlightRule
{
    public bool Enabled { get; set; } = true;
    public string Pattern { get; set; } = "";
    /// <summary>True = <see cref="Pattern"/> ist ein regulärer Ausdruck, sonst ganzes Wort.</summary>
    public bool IsRegex { get; set; }
    public bool IgnoreCase { get; set; } = true;
    /// <summary>Vordergrundfarbe „#RRGGBB“ oder null (unverändert).</summary>
    public string? Foreground { get; set; }
    /// <summary>Hintergrundfarbe „#RRGGBB“ oder null (unverändert).</summary>
    public string? Background { get; set; }
    public bool Bold { get; set; }
    public bool Underline { get; set; }

    public HighlightRule Clone() => (HighlightRule)MemberwiseClone();
}
