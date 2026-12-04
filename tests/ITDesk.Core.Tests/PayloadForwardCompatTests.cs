using System.Text;
using System.Text.Json.Nodes;
using ITDesk.Crypto;
using ITDesk.Data.Common;

namespace ITDesk.Core.Tests;

/// <summary>
/// Vorwärtskompatibilität der verschlüsselten Payloads: Felder, die eine neuere Version schreibt, müssen ein Speichern
/// durch diese (ältere) Version unverändert überstehen (<c>JsonExtensionData</c>, siehe docs/UPDATES.md).
/// </summary>
public class PayloadForwardCompatTests
{
    private static readonly Vault Vault = Vault.CreateTeam();
    private static readonly RecordCodec Codec = new(Vault, "anna");

    /// <summary>Datensatz so verändern, als hätte ihn eine neuere Version mit zusätzlichen Feldern geschrieben.</summary>
    private static byte[] AddFutureFields(byte[] blob, string purpose)
    {
        var json = JsonNode.Parse(Vault.Decrypt(blob, purpose))!.AsObject();
        json["FutureFlag"] = true;
        json["FutureSettings"] = new JsonObject { ["Mode"] = "x", ["Values"] = new JsonArray(1, 2, 3) };
        return Vault.Encrypt(Encoding.UTF8.GetBytes(json.ToJsonString()), purpose);
    }

    private static JsonObject Read(byte[] blob, string purpose) => JsonNode.Parse(Vault.Decrypt(blob, purpose))!.AsObject();

    private static void AssertFutureFields(JsonObject json)
    {
        Assert.True(json["FutureFlag"]!.GetValue<bool>());
        Assert.Equal("x", json["FutureSettings"]!["Mode"]!.GetValue<string>());
        Assert.Equal(3, json["FutureSettings"]!["Values"]!.AsArray().Count);
    }

    [Fact]
    public void Entry_keeps_unknown_fields_through_edit_and_save()
    {
        var entry = new Entry { Name = "srv01", Type = ConnectionType.Ssh, Host = "srv01.local" };
        var purpose = RecordCodec.EntryPurpose(entry.Id);
        var blob = AddFutureFields(Codec.EncodeEntry(entry), purpose);

        var loaded = Codec.DecodeEntry(entry.Id, null, 1, DateTimeOffset.UtcNow, blob, false, false);
        Assert.NotNull(loaded.UnknownFields);
        Assert.Equal(2, loaded.UnknownFields!.Count);

        // Ältere Version bearbeitet die Sitzung (auch über eine Kopie) und speichert.
        var edited = loaded.Clone();
        edited.Host = "srv01.example";
        var saved = Read(Codec.EncodeEntry(edited), purpose);

        Assert.Equal("srv01.example", saved["Host"]!.GetValue<string>());
        AssertFutureFields(saved);
    }

    [Fact]
    public void Folder_sshkey_and_highlight_set_keep_unknown_fields()
    {
        var folder = new Folder { Name = "Kunden" };
        var fp = RecordCodec.FolderPurpose(folder.Id);
        var f = Codec.DecodeFolder(folder.Id, null, 1, DateTimeOffset.UtcNow, AddFutureFields(Codec.EncodeFolder(folder), fp));
        f.Name = "Kunden neu";
        AssertFutureFields(Read(Codec.EncodeFolder(f), fp));

        var key = new SshKey { Name = "deploy", KeyType = "ssh-ed25519", Fingerprint = "SHA256:x", PublicKey = "ssh-ed25519 AAAA" };
        var kp = RecordCodec.ObjectPurpose(RecordCodec.KindSshKey, key.Id);
        var k = Codec.DecodeSshKey(key.Id, 1, DateTimeOffset.UtcNow, AddFutureFields(Codec.EncodeSshKey(key), kp), false);
        AssertFutureFields(Read(Codec.EncodeSshKey(k), kp));

        var set = new HighlightSet { Name = "Switches" };
        var hp = RecordCodec.ObjectPurpose(RecordCodec.KindHighlight, set.Id);
        var h = Codec.DecodeHighlightSet(set.Id, 1, DateTimeOffset.UtcNow, AddFutureFields(Codec.EncodeHighlightSet(set), hp));
        AssertFutureFields(Read(Codec.EncodeHighlightSet(h), hp));
    }

    [Fact]
    public void Known_fields_are_not_duplicated_and_new_items_have_no_extras()
    {
        var entry = new Entry { Name = "web", Type = ConnectionType.Web, Url = "https://intranet" };
        var purpose = RecordCodec.EntryPurpose(entry.Id);
        var loaded = Codec.DecodeEntry(entry.Id, null, 1, DateTimeOffset.UtcNow, Codec.EncodeEntry(entry), false, false);
        Assert.Null(loaded.UnknownFields);

        var raw = Encoding.UTF8.GetString(Vault.Decrypt(Codec.EncodeEntry(loaded), purpose));
        Assert.Equal(1, CountOccurrences(raw, "\"Name\""));
    }

    private static int CountOccurrences(string s, string what)
    {
        var n = 0;
        for (var i = s.IndexOf(what, StringComparison.Ordinal); i >= 0; i = s.IndexOf(what, i + 1, StringComparison.Ordinal)) n++;
        return n;
    }
}
