using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ITDesk.Core;

/// <summary>Zustand der Bitwarden-CLI (<c>bw status</c>).</summary>
public enum BitwardenState { Unauthenticated, Locked, Unlocked }

/// <summary>
/// JSON der offiziellen Bitwarden-CLI (<c>bw</c>) lesen und schreiben. Logins, die IT-Desk anlegt, tragen die Felder
/// <see cref="IdField"/> und <see cref="SourceField"/>; nur solche fasst der Abgleich an.
/// </summary>
public static class BitwardenJson
{
    public const string IdField = "itdesk-id";
    public const string SourceField = "itdesk-quelle";
    public const string ManagedNote = "Verwaltet von IT-Desk. Änderungen hier überschreibt der nächste Abgleich – bitte in IT-Desk ändern.";

    public static (BitwardenState State, string? Email, string? ServerUrl) ParseStatus(string json)
    {
        var s = JsonSerializer.Deserialize(json, BitwardenJsonContext.Default.BwStatus) ?? new BwStatus();
        var state = s.Status switch
        {
            "unlocked" => BitwardenState.Unlocked,
            "locked" => BitwardenState.Locked,
            _ => BitwardenState.Unauthenticated,
        };
        return (state, s.UserEmail, s.ServerUrl);
    }

    /// <summary>ID des Ordners mit diesem Namen (Groß-/Kleinschreibung egal) oder null.</summary>
    public static string? FindFolder(string json, string name) =>
        (JsonSerializer.Deserialize(json, BitwardenJsonContext.Default.ListBwFolder) ?? [])
            .FirstOrDefault(f => f.Id is not null && string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))?.Id;

    /// <summary>ID aus der Antwort auf <c>bw create …</c>.</summary>
    public static string? CreatedId(string json) => JsonSerializer.Deserialize(json, BitwardenJsonContext.Default.BwFolder)?.Id;

    /// <summary>
    /// Bitwarden-IDs sind GUIDs. Nur solche gehen als Argument an <c>bw</c>: Eine per npm installierte CLI läuft über cmd.exe,
    /// dort könnte eine präparierte ID („x&amp;calc“) von einem bösartigen Server sonst einen Befehl einschleusen.
    /// </summary>
    public static bool IsItemId(string? id) => Guid.TryParseExact(id, "D", out _);

    /// <summary>
    /// Von IT-Desk angelegte Logins einer Liste (<c>bw list items</c>); andere Einträge werden übergangen, ebenso Einträge mit
    /// ungültiger ID und Einträge einer Organisation (die sähen andere mit).
    /// </summary>
    public static List<VaultLogin> ParseLogins(string json)
    {
        var list = new List<VaultLogin>();
        if (JsonNode.Parse(json) is not JsonArray items) return list;
        foreach (var node in items)
        {
            if (node is not JsonObject raw || raw.Deserialize(BitwardenJsonContext.Default.BwItem) is not { } item) continue;
            var id = item.Fields?.FirstOrDefault(f => f.Name == IdField)?.Value;
            var source = item.Fields?.FirstOrDefault(f => f.Name == SourceField)?.Value;
            if (!IsItemId(item.Id) || item.OrganizationId is not null || item.Type != 1 || id is null || source is null) continue;
            list.Add(new VaultLogin(item.Id, item.Name ?? "", item.Login?.Username, item.Login?.Password,
                item.Login?.Uris?.FirstOrDefault()?.Uri, item.Notes, item.Login?.Totp, id, source, raw.ToJsonString()));
        }
        return list;
    }

    /// <summary>Login als kodiertes JSON (Base64), wie <c>bw create item</c> und <c>bw edit item</c> es auf stdin erwarten.</summary>
    public static string EncodeLogin(VaultLogin login, string folderId)
    {
        ArgumentNullException.ThrowIfNull(login);
        if (login.Raw is { } raw && JsonNode.Parse(raw) is JsonObject existing) return Encode(Merge(existing, login, folderId));
        var item = new BwItem
        {
            Id = login.Id,
            FolderId = folderId,
            Type = 1,
            Name = login.Name,
            Notes = login.Notes,
            Fields =
            [
                new BwField { Name = IdField, Value = login.ItDeskId, Type = 0 },
                new BwField { Name = SourceField, Value = login.SourceKey, Type = 0 },
            ],
            Login = new BwLogin
            {
                Username = login.Username,
                Password = login.Password,
                Totp = login.Totp,
                Uris = login.Uri is null ? [] : [new BwUri { Uri = login.Uri }],
            },
        };
        return Encode(JsonSerializer.Serialize(item, BitwardenJsonContext.Default.BwItem));
    }

    /// <summary>
    /// Update eines bestehenden Eintrags: nur die von IT-Desk verwalteten Werte ändern. Eigene Felder, weitere Adressen,
    /// Erkennungsregeln, Favorit, Nachfrage und ein selbst gewählter Ordner bleiben, wie sie in Bitwarden sind.
    /// </summary>
    private static string Merge(JsonObject item, VaultLogin login, string folderId)
    {
        item["name"] = login.Name;
        item["notes"] = login.Notes;
        if (!item.ContainsKey("folderId")) item["folderId"] = folderId;

        var fields = item["fields"] as JsonArray ?? [];
        for (var i = fields.Count - 1; i >= 0; i--)
        {
            var name = fields[i]?["name"]?.GetValue<string>();
            if (name is IdField or SourceField) fields.RemoveAt(i);
        }
        fields.Add((JsonNode)new JsonObject { ["name"] = IdField, ["value"] = login.ItDeskId, ["type"] = 0 });
        fields.Add((JsonNode)new JsonObject { ["name"] = SourceField, ["value"] = login.SourceKey, ["type"] = 0 });
        item["fields"] = fields;

        if (item["login"] is not JsonObject l)
        {
            l = [];
            item["login"] = l;
        }
        l["username"] = login.Username;
        l["password"] = login.Password;
        l["totp"] = login.Totp;
        // Die erste Adresse ist die von IT-Desk (siehe ParseLogins); weitere hat jemand in Bitwarden ergänzt.
        var uris = l["uris"] as JsonArray ?? [];
        if (login.Uri is null)
        {
            if (uris.Count > 0) uris.RemoveAt(0);
        }
        else if (uris.Count > 0 && uris[0] is JsonObject first) first["uri"] = login.Uri;
        else uris.Insert(0, new JsonObject { ["match"] = null, ["uri"] = login.Uri });
        l["uris"] = uris;
        return item.ToJsonString();
    }

    public static string EncodeFolder(string name) =>
        Encode(JsonSerializer.Serialize(new BwFolder { Name = name }, BitwardenJsonContext.Default.BwFolder));

    private static string Encode(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
}

internal sealed class BwStatus
{
    public string? ServerUrl { get; set; }
    public string? UserEmail { get; set; }
    public string? Status { get; set; }
}

internal sealed class BwFolder
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Id { get; set; }
    public string? Name { get; set; }
}

internal sealed class BwItem
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Id { get; set; }
    public string? OrganizationId { get; set; }
    public string? FolderId { get; set; }
    public int Type { get; set; }
    public int Reprompt { get; set; }
    public string? Name { get; set; }
    public string? Notes { get; set; }
    public bool Favorite { get; set; }
    public List<BwField>? Fields { get; set; }
    public BwLogin? Login { get; set; }
}

internal sealed class BwField
{
    public string? Name { get; set; }
    public string? Value { get; set; }
    public int Type { get; set; }
}

internal sealed class BwLogin
{
    public List<BwUri>? Uris { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string? Totp { get; set; }
}

internal sealed class BwUri
{
    public int? Match { get; set; }
    public string? Uri { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(BwStatus))]
[JsonSerializable(typeof(BwFolder))]
[JsonSerializable(typeof(List<BwFolder>))]
[JsonSerializable(typeof(BwItem))]
[JsonSerializable(typeof(List<BwItem>))]
internal sealed partial class BitwardenJsonContext : JsonSerializerContext;
