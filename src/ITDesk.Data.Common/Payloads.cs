using System.Text.Json;
using System.Text.Json.Serialization;
using ITDesk.Core;

namespace ITDesk.Data.Common;

/// <summary>
/// Basis aller Payloads: Felder, die diese Version nicht kennt (z. B. von einer neueren IT-Desk-Version), landen beim Lesen
/// in <see cref="Extra"/> und werden beim Schreiben unverändert wieder ausgegeben (<c>JsonExtensionData</c>).
/// </summary>
internal abstract class ExtensiblePayload
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>Verschlüsselter Inhalt eines Ordners (alles außer ID/Struktur).</summary>
internal sealed class FolderPayload : ExtensiblePayload
{
    public string Name { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public string? UpdatedBy { get; set; }
    public string? Icon { get; set; }
    public string? Color { get; set; }
    public int? SortOrder { get; set; }
    public HighlightMode HighlightMode { get; set; }
    public Guid? HighlightSetId { get; set; }
}

/// <summary>Verschlüsselter Inhalt eines Eintrags. Das Passwort liegt separat in der Spalte <c>secret</c>.</summary>
internal sealed class EntryPayload : ExtensiblePayload
{
    public string Name { get; set; } = "";
    [JsonConverter(typeof(ConnectionTypeJsonConverter))]
    public ConnectionType Type { get; set; }
    public string? Host { get; set; }
    public int? Port { get; set; }
    public string? Username { get; set; }
    public string? Domain { get; set; }
    public string? Url { get; set; }
    public string? Description { get; set; }
    public string? Notes { get; set; }
    public bool IsFavorite { get; set; }
    public string? IconImage { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public string? UpdatedBy { get; set; }
    public string? Icon { get; set; }
    public string? Color { get; set; }
    public int? SortOrder { get; set; }

    // RDP
    public bool RdpExternal { get; set; }
    public string? RdpGateway { get; set; }
    public string? RdpGatewayUsername { get; set; }
    public RdpAudioMode RdpAudio { get; set; }
    public bool RdpRedirectDrives { get; set; }
    public bool RdpRedirectPrinters { get; set; }
    public bool RdpRedirectSmartCards { get; set; }
    public bool RdpMultiMonitor { get; set; }
    public bool RdpSystemKeys { get; set; }

    // SSH (ab Format 2)
    public Guid? SshKeyId { get; set; }
    public Guid? JumpHostId { get; set; }
    public bool UseAgent { get; set; }
    public List<PortForward>? PortForwards { get; set; }
    public HighlightMode HighlightMode { get; set; }
    public Guid? HighlightSetId { get; set; }
    public SshExtras? SshExtras { get; set; }
    public TerminalProfile? TerminalOverride { get; set; }

    // Weitere Typen: typ-spezifische Einstellungen (Seriell, Datenbank, VPN …)
    public Dictionary<string, string>? Options { get; set; }

}

/// <summary>
/// Sitzungstyp tolerant lesen und kompatibel schreiben: bekannte Typen älterer Versionen als Name,
/// neuere als Zahl (ältere Versionen lesen Zahlen auch für unbekannte Werte, an unbekannten Namen scheitern sie).
/// Unbekannte Namen ergeben <see cref="ConnectionTypeInfo.Unknown"/> statt eines Fehlers.
/// </summary>
internal sealed class ConnectionTypeJsonConverter : JsonConverter<ConnectionType>
{
    public override ConnectionType Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
    {
        JsonTokenType.Number when reader.TryGetInt32(out var n) => (ConnectionType)n,
        JsonTokenType.String when Enum.TryParse<ConnectionType>(reader.GetString(), true, out var t) && !int.TryParse(reader.GetString(), out _) => t,
        JsonTokenType.String or JsonTokenType.Number => ConnectionTypeInfo.Unknown,
        _ => throw new JsonException("Ungültiger Sitzungstyp."),
    };

    public override void Write(Utf8JsonWriter writer, ConnectionType value, JsonSerializerOptions options)
    {
        if (value is >= 0 and <= ConnectionTypeInfo.LegacyMax) writer.WriteStringValue(value.ToString());
        else writer.WriteNumberValue((int)value);
    }
}

/// <summary>Öffentlicher Teil eines SSH-Schlüssels (verschlüsselt in <c>objects.data</c>).</summary>
internal sealed class SshKeyPayload : ExtensiblePayload
{
    public string Name { get; set; } = "";
    public string KeyType { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public string PublicKey { get; set; } = "";
    public string? Comment { get; set; }
    public bool HasPassphrase { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public string? UpdatedBy { get; set; }
}

/// <summary>Privater Schlüssel + Passphrase (verschlüsselt in <c>objects.secret</c>).</summary>
internal sealed class SshKeySecretPayload : ExtensiblePayload
{
    public string PrivateKey { get; set; } = "";
    public string? Passphrase { get; set; }
}

/// <summary>Metadaten eines Anhangs (verschlüsselt in <c>objects.data</c>); der Inhalt liegt in <c>objects.secret</c>.</summary>
internal sealed class AttachmentPayload : ExtensiblePayload
{
    public string Name { get; set; } = "";
    public Guid EntryId { get; set; }
    public long Size { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public string? UpdatedBy { get; set; }
}

internal sealed class HighlightSetPayload : ExtensiblePayload
{
    public string Name { get; set; } = "";
    public bool IsDefault { get; set; }
    public List<HighlightRule> Rules { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public string? UpdatedBy { get; set; }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(FolderPayload))]
[JsonSerializable(typeof(EntryPayload))]
[JsonSerializable(typeof(SshKeyPayload))]
[JsonSerializable(typeof(SshKeySecretPayload))]
[JsonSerializable(typeof(HighlightSetPayload))]
[JsonSerializable(typeof(AttachmentPayload))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
internal sealed partial class PayloadJsonContext : JsonSerializerContext;
