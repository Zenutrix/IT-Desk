using System.Text.Json;
using System.Text.Json.Serialization;
using ITDesk.Core;

namespace ITDesk.Data.Common;

/// <summary>Verschlüsselter Inhalt eines Ordners (alles außer ID/Struktur).</summary>
internal sealed class FolderPayload
{
    public string Name { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public string? UpdatedBy { get; set; }
    public string? Icon { get; set; }
    public string? Color { get; set; }
}

/// <summary>Verschlüsselter Inhalt eines Eintrags. Das Passwort liegt separat in der Spalte <c>secret</c>.</summary>
internal sealed class EntryPayload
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

    // RDP
    public bool RdpExternal { get; set; }

    // SSH (ab Format 2)
    public Guid? SshKeyId { get; set; }
    public Guid? JumpHostId { get; set; }
    public bool UseAgent { get; set; }
    public List<PortForward>? PortForwards { get; set; }
    public HighlightMode HighlightMode { get; set; }
    public Guid? HighlightSetId { get; set; }

    // Weitere Typen: typ-spezifische Einstellungen (Seriell, Datenbank, VPN …)
    public Dictionary<string, string>? Options { get; set; }

    /// <summary>Felder, die diese Version nicht kennt (aus neueren Versionen) – werden unverändert zurückgeschrieben.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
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
internal sealed class SshKeyPayload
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
internal sealed class SshKeySecretPayload
{
    public string PrivateKey { get; set; } = "";
    public string? Passphrase { get; set; }
}

internal sealed class HighlightSetPayload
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
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
internal sealed partial class PayloadJsonContext : JsonSerializerContext;
