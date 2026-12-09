using ITDesk.Protocols.Remote.Plugins;
using Xunit;

namespace ITDesk.Core.Tests;

/// <summary>Manifest-Plugins: Prüfung beim Laden, sicherer Programmaufruf ohne Shell, Passwort nie in der Befehlszeile.</summary>
public class PluginTests
{
    private const string Valid = """
        {
          "schema": 1,
          "id": "beispiel.winscp",
          "name": "WinSCP",
          "version": "1.0.0",
          "author": "Beispiel",
          "description": "Dateien per SFTP mit WinSCP",
          "category": "Dateien",
          "fields": [
            { "key": "host", "label": "Host", "kind": "host", "required": true },
            { "key": "port", "label": "Port", "kind": "port", "default": "22" },
            { "key": "user", "label": "Benutzer", "kind": "username" },
            { "key": "password", "label": "Passwort", "kind": "password" },
            { "key": "path", "label": "Startordner", "kind": "text" }
          ],
          "launch": {
            "windows": { "program": "C:\\Tools\\WinSCP.exe", "args": ["sftp://{user}@{host}:{port}/", "/rawsettings", "Path={path}"] },
            "linux":   { "program": "/usr/bin/winscp", "args": ["sftp://{user}@{host}:{port}/"] },
            "macos":   { "program": "/usr/local/bin/winscp", "args": ["sftp://{user}@{host}:{port}/"] },
            "password": "env:WINSCP_PASSWORD"
          }
        }
        """;

    private static PluginDefinition Load(string json)
    {
        var p = PluginDefinition.Parse(json, "test");
        Assert.True(p.IsValid, string.Join("; ", p.Errors));
        return p;
    }

    private static Entry NewEntry(PluginDefinition p, string host = "files.beispiel.test", string? user = "anna", string? path = null)
    {
        var e = new Entry { Name = "x", Type = ConnectionType.Plugin, Host = host, Username = user };
        e.Set(PluginDefinition.IdOption, p.Manifest!.Id);
        if (path is not null) e.Set(PluginDefinition.FieldOption("path"), path);
        return e;
    }

    [Fact]
    public void Gueltiges_Manifest_wird_geladen()
    {
        var p = Load(Valid);
        Assert.Equal("beispiel.winscp", p.Manifest!.Id);
        Assert.Equal(5, p.Manifest.Fields.Count);
        Assert.Equal(64, p.Sha256Hex.Length);
    }

    [Fact]
    public void Aufruf_wird_ohne_Shell_gebaut_Passwort_nur_in_Umgebung()
    {
        var p = Load(Valid);
        var spec = p.BuildCommand(NewEntry(p, path: "/var/www"), "Geheim-1", PluginPlatform.Windows, out var error);
        Assert.Null(error);
        Assert.NotNull(spec);
        Assert.Equal(@"C:\Tools\WinSCP.exe", spec.Program);
        Assert.Equal(["sftp://anna@files.beispiel.test:22/", "/rawsettings", "Path=/var/www"], spec.Arguments);
        Assert.DoesNotContain(spec.Arguments, a => a.Contains("Geheim-1"));
        Assert.Equal("Geheim-1", spec.Environment!["WINSCP_PASSWORD"]);
    }

    [Fact]
    public void Argument_mit_leerem_optionalen_Feld_entfaellt()
    {
        var p = Load(Valid);
        var spec = p.BuildCommand(NewEntry(p), null, PluginPlatform.Windows, out _);
        Assert.Equal(["sftp://anna@files.beispiel.test:22/", "/rawsettings"], spec!.Arguments);
    }

    [Theory]
    [InlineData("-oProxyCommand=calc")]   // führendes „-“ wäre eine Option
    [InlineData("bad host")]
    public void Unsichere_Werte_werden_abgelehnt(string host)
    {
        var p = Load(Valid);
        Assert.Null(p.BuildCommand(NewEntry(p, host: host), null, PluginPlatform.Windows, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void Pflichtfeld_fehlt()
    {
        var p = Load(Valid);
        var e = NewEntry(p);
        e.Host = null;
        Assert.Null(p.BuildCommand(e, null, PluginPlatform.Windows, out var error));
        Assert.Contains("Host", error);
    }

    [Theory]
    [InlineData("\"id\": \"beispiel.winscp\"", "\"id\": \"Böse ID\"")]                                  // ungültige ID
    [InlineData("\"Path={path}\"", "\"Pass={password}\"")]                                             // Passwort in der Befehlszeile
    [InlineData("\"Path={path}\"", "\"X={unbekannt}\"")]                                               // unbekannter Platzhalter
    [InlineData("C:\\\\Tools\\\\WinSCP.exe", "C:\\\\Tools\\\\{host}.exe")]                             // Platzhalter im Programm
    [InlineData("\"schema\": 1", "\"schema\": 99")]                                                    // unbekannte Schema-Version
    [InlineData("\"env:WINSCP_PASSWORD\"", "\"env:PATH\"")]                                            // Umgebung, die das Programm umlenkt
    [InlineData("\"kind\": \"text\"", "\"kind\": \"script\"")]                                         // unbekannte Feldart
    public void Unsichere_Manifeste_werden_abgelehnt(string from, string to)
    {
        var p = PluginDefinition.Parse(Valid.Replace(from, to), "test");
        Assert.False(p.IsValid);
        Assert.NotEmpty(p.Errors);
    }

    [Fact]
    public void Kaputtes_JSON_wird_abgelehnt() => Assert.False(PluginDefinition.Parse("{ nicht json", "test").IsValid);

    [Fact]
    public void Anderer_Inhalt_ergibt_anderen_Hash()
    {
        var a = Load(Valid);
        var b = Load(Valid.Replace("1.0.0", "1.0.1"));
        Assert.NotEqual(a.Sha256Hex, b.Sha256Hex);
    }

    [Fact]
    public void Katalog_liest_Ordner_und_meldet_Fehler()
    {
        var dir = Directory.CreateTempSubdirectory("itdesk-plugins-");
        try
        {
            Directory.CreateDirectory(Path.Combine(dir.FullName, "ok"));
            File.WriteAllText(Path.Combine(dir.FullName, "ok", "plugin.json"), Valid);
            Directory.CreateDirectory(Path.Combine(dir.FullName, "kaputt"));
            File.WriteAllText(Path.Combine(dir.FullName, "kaputt", "plugin.json"), "{}");
            var all = PluginCatalog.Load(dir.FullName);
            Assert.Equal(2, all.Count);
            Assert.Single(all, p => p.IsValid);
            Assert.Single(all, p => !p.IsValid);
        }
        finally { dir.Delete(true); }
    }
}
