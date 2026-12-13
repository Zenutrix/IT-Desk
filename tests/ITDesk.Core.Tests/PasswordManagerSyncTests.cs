using ITDesk.Core;

namespace ITDesk.Core.Tests;

public sealed class PasswordManagerSyncTests
{
    private const string Src = "quelle-a";

    private static VaultLogin Want(string itdeskId, string name = "Portal", string? pw = "pw") =>
        new(null, name, "admin", pw, "https://portal.test", null, null, itdeskId, Src);

    private static VaultLogin Have(string id, string itdeskId, string name = "Portal", string? pw = "pw", string source = Src) =>
        new(id, name, "admin", pw, "https://portal.test", null, null, itdeskId, source);

    [Fact]
    public void New_entries_are_created()
    {
        var plan = PasswordManagerSync.Plan([Want("e1")], [], Src);
        Assert.Equal("e1", Assert.Single(plan.Create).ItDeskId);
        Assert.Empty(plan.Update);
        Assert.Empty(plan.Delete);
    }

    [Fact]
    public void Unchanged_entries_are_left_alone()
    {
        var plan = PasswordManagerSync.Plan([Want("e1")], [Have("bw1", "e1")], Src);
        Assert.True(plan.IsEmpty);
    }

    [Fact]
    public void Changed_entries_are_updated_with_the_vault_id()
    {
        var plan = PasswordManagerSync.Plan([Want("e1", pw: "neu")], [Have("bw1", "e1")], Src);
        var update = Assert.Single(plan.Update);
        Assert.Equal("bw1", update.Id);
        Assert.Equal("neu", update.Password);
    }

    [Fact]
    public void Entries_gone_from_itdesk_are_removed_but_only_from_this_source()
    {
        var plan = PasswordManagerSync.Plan([], [Have("bw1", "e1"), Have("bw2", "e2", source: "andere-quelle")], Src);
        Assert.Equal(["bw1"], plan.Delete);
    }

    [Fact]
    public void Duplicates_in_the_vault_are_cleaned_up()
    {
        var plan = PasswordManagerSync.Plan([Want("e1")], [Have("bw1", "e1"), Have("bw2", "e1")], Src);
        Assert.Equal(["bw2"], plan.Delete);
        Assert.Empty(plan.Create);
    }

    [Fact]
    public void Web_only_scope_takes_web_entries_with_credentials()
    {
        var web = new Entry { Type = ConnectionType.Web, Url = "https://a.test", Username = "u" };
        var webNoCreds = new Entry { Type = ConnectionType.Web, Url = "https://b.test" };
        var rdp = new Entry { Type = ConnectionType.Rdp, Host = "srv", Username = "u", HasPassword = true };
        Assert.True(PasswordManagerSync.InScope(web, webOnly: true));
        Assert.False(PasswordManagerSync.InScope(webNoCreds, webOnly: true));
        Assert.False(PasswordManagerSync.InScope(rdp, webOnly: true));
        Assert.True(PasswordManagerSync.InScope(rdp, webOnly: false));
    }

    [Fact]
    public void Uri_uses_the_url_for_web_and_the_host_otherwise()
    {
        Assert.Equal("https://a.test/login", PasswordManagerSync.UriFor(new Entry { Type = ConnectionType.Web, Url = "https://a.test/login" }));
        Assert.Equal("rdp://srv01:3390", PasswordManagerSync.UriFor(new Entry { Type = ConnectionType.Rdp, Host = "srv01", Port = 3390 }));
        Assert.Equal("ssh://linux01", PasswordManagerSync.UriFor(new Entry { Type = ConnectionType.Ssh, Host = "linux01" }));
        Assert.Null(PasswordManagerSync.UriFor(new Entry { Type = ConnectionType.Rdp }));
    }
}

public sealed class BitwardenJsonTests
{
    [Fact]
    public void Status_is_parsed()
    {
        var (state, email, server) = BitwardenJson.ParseStatus("""{"serverUrl":"https://vault.bitwarden.eu","lastSync":null,"userEmail":"a@b.test","userId":"x","status":"locked"}""");
        Assert.Equal(BitwardenState.Locked, state);
        Assert.Equal("a@b.test", email);
        Assert.Equal("https://vault.bitwarden.eu", server);
        Assert.Equal(BitwardenState.Unauthenticated, BitwardenJson.ParseStatus("""{"status":"unauthenticated"}""").State);
    }

    [Fact]
    public void Folder_is_found_by_name()
    {
        const string json = """[{"object":"folder","id":null,"name":"No Folder"},{"object":"folder","id":"f1","name":"it-desk"}]""";
        Assert.Equal("f1", BitwardenJson.FindFolder(json, "IT-Desk"));
        Assert.Null(BitwardenJson.FindFolder(json, "Privat"));
    }

    [Fact]
    public void Only_logins_created_by_itdesk_are_read()
    {
        const string json = """
            [{"object":"item","id":"11111111-1111-1111-1111-111111111111","type":1,"name":"Portal","notes":"n","fields":[{"name":"itdesk-id","value":"e1","type":0},{"name":"itdesk-quelle","value":"q","type":0}],
              "login":{"uris":[{"match":null,"uri":"https://p.test"}],"username":"u","password":"p","totp":null}},
             {"object":"item","id":"22222222-2222-2222-2222-222222222222","type":1,"name":"Eigenes","login":{"username":"x","password":"y"}},
             {"object":"item","id":"33333333-3333-3333-3333-333333333333","type":2,"name":"Notiz","fields":[{"name":"itdesk-id","value":"e3","type":0},{"name":"itdesk-quelle","value":"q","type":0}]}]
            """;
        var login = Assert.Single(BitwardenJson.ParseLogins(json));
        Assert.Equal(new VaultLogin("11111111-1111-1111-1111-111111111111", "Portal", "u", "p", "https://p.test", "n", null, "e1", "q"), login with { Raw = null });
        Assert.NotNull(login.Raw); // ganzer Eintrag, damit ein Update nichts verliert
    }

    [Fact]
    public void Untrusted_ids_and_organization_items_are_ignored()
    {
        // Die ID geht als Argument an bw – bei einer npm-Installation über cmd.exe. Ein bösartiger Server darf darüber keinen
        // Befehl einschleusen. Organisations-Einträge sehen andere mit: Dort schreibt IT-Desk nie Passwörter hinein.
        const string json = """
            [{"object":"item","id":"x&calc","type":1,"name":"Böse","fields":[{"name":"itdesk-id","value":"e1","type":0},{"name":"itdesk-quelle","value":"q","type":0}],"login":{}},
             {"object":"item","id":"44444444-4444-4444-4444-444444444444","organizationId":"55555555-5555-5555-5555-555555555555","type":1,"name":"Geteilt",
              "fields":[{"name":"itdesk-id","value":"e2","type":0},{"name":"itdesk-quelle","value":"q","type":0}],"login":{}}]
            """;
        Assert.Empty(BitwardenJson.ParseLogins(json));
        Assert.False(BitwardenJson.IsItemId("x&calc"));
        Assert.True(BitwardenJson.IsItemId("44444444-4444-4444-4444-444444444444"));
    }

    [Fact]
    public void Encoded_login_roundtrips()
    {
        var login = new VaultLogin("11111111-1111-1111-1111-111111111111", "Portal", "u", "p", "https://p.test", BitwardenJson.ManagedNote, "otpauth://totp/x?secret=AB", "e1", "q");
        var json = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(BitwardenJson.EncodeLogin(login, "f1")));
        Assert.Contains("\"folderId\":\"f1\"", json, StringComparison.Ordinal);
        Assert.Equal(login, Assert.Single(BitwardenJson.ParseLogins("[" + json + "]")) with { Raw = null });
    }

    [Fact]
    public void Update_keeps_what_was_added_in_bitwarden()
    {
        // In Bitwarden ergänzt: eigenes Feld, zweite Adresse mit Erkennungsregel, Favorit, Nachfrage, anderer Ordner.
        const string json = """
            [{"object":"item","id":"11111111-1111-1111-1111-111111111111","organizationId":null,"folderId":"privat","type":1,"reprompt":1,"name":"Portal","notes":"n","favorite":true,
              "fields":[{"name":"Kundennummer","value":"4711","type":0},{"name":"itdesk-id","value":"e1","type":0},{"name":"itdesk-quelle","value":"q","type":0}],
              "login":{"uris":[{"match":3,"uri":"https://p.test"},{"match":null,"uri":"https://sso.p.test"}],"username":"u","password":"alt","totp":null,
                       "passwordRevisionDate":null},"collectionIds":[]}]
            """;
        var have = Assert.Single(BitwardenJson.ParseLogins(json));
        var plan = PasswordManagerSync.Plan(
            [new VaultLogin(null, "Portal neu", "u", "neu", "https://p2.test", "n", null, "e1", "q")], [have], "q");
        var update = Assert.Single(plan.Update);

        var encoded = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(BitwardenJson.EncodeLogin(update, "itdesk-ordner")));
        using var doc = System.Text.Json.JsonDocument.Parse(encoded);
        var item = doc.RootElement;
        Assert.Equal("Portal neu", item.GetProperty("name").GetString());
        Assert.Equal("neu", item.GetProperty("login").GetProperty("password").GetString());
        Assert.Equal("privat", item.GetProperty("folderId").GetString()); // verschoben bleibt verschoben
        Assert.True(item.GetProperty("favorite").GetBoolean());
        Assert.Equal(1, item.GetProperty("reprompt").GetInt32());
        var fields = item.GetProperty("fields").EnumerateArray().Select(f => (f.GetProperty("name").GetString(), f.GetProperty("value").GetString())).ToList();
        Assert.Contains(("Kundennummer", "4711"), fields);
        Assert.Contains(("itdesk-id", "e1"), fields);
        Assert.Equal(3, fields.Count);
        var uris = item.GetProperty("login").GetProperty("uris").EnumerateArray().ToList();
        Assert.Equal(2, uris.Count);
        Assert.Equal("https://p2.test", uris[0].GetProperty("uri").GetString()); // verwaltete Adresse ersetzt …
        Assert.Equal(3, uris[0].GetProperty("match").GetInt32());                // … mit ihrer Erkennungsregel
        Assert.Equal("https://sso.p.test", uris[1].GetProperty("uri").GetString()); // eigene Adresse bleibt
    }

    [Fact]
    public void Many_deletions_at_once_look_suspicious()
    {
        const string Src = "quelle-a";
        static VaultLogin Want(string itdeskId) => new(null, "Portal", "admin", "pw", "https://portal.test", null, null, itdeskId, Src);
        var existing = Enumerable.Range(1, 10).Select(i => new VaultLogin($"i{i}", "Portal", "admin", "pw", "https://portal.test", null, null, $"e{i}", Src)).ToList();
        // Alles weg (z. B. Datenquelle noch nicht geladen): verdächtig
        Assert.True(PasswordManagerSync.Plan([], existing, Src).LooksLikeMassDelete);
        // Die Hälfte weg: verdächtig
        Assert.True(PasswordManagerSync.Plan(existing.Skip(5).Select(h => Want(h.ItDeskId)), existing, Src).LooksLikeMassDelete);
        // Zwei gelöscht: normal
        Assert.False(PasswordManagerSync.Plan(existing.Skip(2).Select(h => Want(h.ItDeskId)), existing, Src).LooksLikeMassDelete);
        // Kleiner Bestand, alles gelöscht: ebenfalls verdächtig
        Assert.True(PasswordManagerSync.Plan([], existing.Take(3), Src).LooksLikeMassDelete);
        Assert.True(PasswordManagerSync.Plan([], existing.Take(1), Src).LooksLikeMassDelete);
        // Kleiner Bestand, einer gelöscht: normal
        Assert.False(PasswordManagerSync.Plan(existing.Take(2).Select(h => Want(h.ItDeskId)), existing.Take(3), Src).LooksLikeMassDelete);
    }
}
