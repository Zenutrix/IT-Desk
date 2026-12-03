using System.Text.Json.Serialization;
using ITDesk.Core;

namespace ITDesk.Data.Sqlite;

/// <summary>Verschlüsselter Inhalt eines Ordners (alles außer ID/Struktur).</summary>
internal sealed class FolderPayload
{
    public string Name { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public string? UpdatedBy { get; set; }
}

/// <summary>Verschlüsselter Inhalt eines Eintrags. Das Passwort liegt separat in der Spalte <c>secret</c>.</summary>
internal sealed class EntryPayload
{
    public string Name { get; set; } = "";
    public ConnectionType Type { get; set; }
    public string? Host { get; set; }
    public int? Port { get; set; }
    public string? Username { get; set; }
    public string? Domain { get; set; }
    public string? Url { get; set; }
    public string? Description { get; set; }
    public string? Notes { get; set; }
    public bool IsFavorite { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public string? UpdatedBy { get; set; }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(FolderPayload))]
[JsonSerializable(typeof(EntryPayload))]
internal sealed partial class PayloadJsonContext : JsonSerializerContext;
