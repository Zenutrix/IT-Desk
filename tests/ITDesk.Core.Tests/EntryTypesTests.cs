using System.Text;
using System.Text.Json;
using ITDesk.Crypto;
using ITDesk.Data.Common;

namespace ITDesk.Core.Tests;

/// <summary>Neue Sitzungstypen: Speicherung, Kompatibilität mit älteren/neueren Versionen, Optionen.</summary>
public sealed class EntryTypesTests : IDisposable
{
    private readonly Vault _vault = Vault.CreateTeam();
    private readonly RecordCodec _codec;

    public EntryTypesTests() => _codec = new RecordCodec(_vault, "test");

    public void Dispose() => _vault.Dispose();

    private string Json(Entry e) => Encoding.UTF8.GetString(_vault.Decrypt(_codec.EncodeEntry(e), RecordCodec.EntryPurpose(e.Id)));

    private Entry Decode(Guid id, string json) =>
        _codec.DecodeEntry(id, null, 1, DateTimeOffset.UtcNow, _vault.Encrypt(Encoding.UTF8.GetBytes(json), RecordCodec.EntryPurpose(id)), false, false);

    [Fact]
    public void Extern_starten_gilt_nur_fuer_Terminal_Typen()
    {
        Assert.True(EntryOptions.SupportsLaunchExternal(ConnectionType.Ssh));
        Assert.True(EntryOptions.SupportsLaunchExternal(ConnectionType.Database));
        Assert.False(EntryOptions.SupportsLaunchExternal(ConnectionType.Rdp));   // eigener Schalter
        Assert.False(EntryOptions.SupportsLaunchExternal(ConnectionType.Web));   // eigener Schalter
        Assert.False(EntryOptions.SupportsLaunchExternal(ConnectionType.Telnet)); // nur im Tab

        var e = new Entry { Name = "x", Type = ConnectionType.Ssh };
        e.SetBool(EntryOptions.LaunchExternal, true);
        Assert.True(e.GetBool(EntryOptions.LaunchExternal));
    }

    [Fact]
    public void Legacy_types_are_written_as_name_new_types_as_number()
    {
        Assert.Contains("\"Type\":\"Rdp\"", Json(new Entry { Name = "a", Type = ConnectionType.Rdp, Host = "h" }));
        Assert.Contains("\"Type\":\"AnyDesk\"", Json(new Entry { Name = "a", Type = ConnectionType.AnyDesk, Host = "123456789" }));
        Assert.Contains("\"Type\":6", Json(new Entry { Name = "a", Type = ConnectionType.Telnet, Host = "h" }));
        Assert.Contains("\"Type\":24", Json(new Entry { Name = "a", Type = ConnectionType.CloudShell, Host = "h" }));
    }

    [Theory]
    [InlineData("\"Ssh\"", ConnectionType.Ssh)]
    [InlineData("\"ssh\"", ConnectionType.Ssh)]
    [InlineData("1", ConnectionType.Ssh)]
    [InlineData("7", ConnectionType.Serial)]
    [InlineData("\"Telnet\"", ConnectionType.Telnet)]
    [InlineData("99", (ConnectionType)99)]
    [InlineData("\"Hologramm\"", ConnectionTypeInfo.Unknown)]
    public void Type_is_read_tolerantly(string raw, ConnectionType expected)
    {
        var id = Guid.NewGuid();
        Assert.Equal(expected, Decode(id, $"{{\"Name\":\"x\",\"Type\":{raw}}}").Type);
    }

    [Fact]
    public void Every_type_roundtrips_with_options()
    {
        foreach (var t in Enum.GetValues<ConnectionType>())
        {
            var e = new Entry { Name = "x", Type = t, Host = "h", Options = { [EntryOptions.VpnKind] = "rasdial", [EntryOptions.DbName] = "crm" } };
            var back = Decode(e.Id, Json(e));
            Assert.Equal(t, back.Type);
            Assert.Equal("rasdial", back.Get(EntryOptions.VpnKind));
            Assert.Equal("crm", back.Get(EntryOptions.DbName));
        }
    }

    [Fact]
    public void Unknown_fields_from_newer_versions_survive_a_save()
    {
        var id = Guid.NewGuid();
        var e = Decode(id, "{\"Name\":\"x\",\"Type\":42,\"Host\":\"h\",\"Zukunft\":{\"a\":[1,2]},\"Flag\":true}");
        Assert.Equal((ConnectionType)42, e.Type);
        Assert.NotNull(e.UnknownFields);

        e.Name = "umbenannt";
        using var doc = JsonDocument.Parse(Json(e));
        Assert.Equal(42, doc.RootElement.GetProperty("Type").GetInt32());
        Assert.Equal("umbenannt", doc.RootElement.GetProperty("Name").GetString());
        Assert.Equal(2, doc.RootElement.GetProperty("Zukunft").GetProperty("a").GetArrayLength());
        Assert.True(doc.RootElement.GetProperty("Flag").GetBoolean());
    }

    [Fact]
    public void Unknown_fields_cannot_override_known_fields()
    {
        using var fields = JsonDocument.Parse("{\"Name\":\"falsch\",\"Neu\":1}");
        var e = new Entry
        {
            Name = "echt", Type = ConnectionType.Ssh, Host = "h",
            UnknownFields = fields.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone()),
        };
        using var doc = JsonDocument.Parse(Json(e));
        Assert.Equal("echt", doc.RootElement.GetProperty("Name").GetString());
        Assert.Equal(1, doc.RootElement.GetProperty("Neu").GetInt32());
    }

    [Fact]
    public void Options_are_sanitized()
    {
        var e = new Entry { Name = "x", Type = ConnectionType.Serial, Host = "COM3" };
        e.Options["serial.baud"] = "115200";
        e.Options["Böse Taste"] = "x";
        e.Options["leer"] = " ";
        e.Options["steuer"] = "a\nb";
        e.Options["lang"] = new string('x', EntryOptions.MaxValueLength + 1);
        var back = Decode(e.Id, Json(e));
        Assert.Equal(["serial.baud"], back.Options.Keys);
    }

    [Fact]
    public void Clone_copies_options()
    {
        var e = new Entry { Name = "x" };
        e.Set(EntryOptions.DbName, "a");
        var c = e.Clone();
        c.Set(EntryOptions.DbName, "b");
        Assert.Equal("a", e.Get(EntryOptions.DbName));
    }

    [Fact]
    public void Serial_settings_roundtrip_and_defaults()
    {
        var e = new Entry { Type = ConnectionType.Serial };
        Assert.Equal(new SerialSettings(), SerialSettings.From(e));
        Assert.Empty(e.Options);

        var s = new SerialSettings(115200, 7, SerialParity.Even, SerialStopBits.Two, SerialFlowControl.RtsCts, SerialNewline.CrLf, true);
        s.ApplyTo(e);
        Assert.Equal(s, SerialSettings.From(e));
        Assert.Equal("115200 7E2 RTS/CTS", s.Summary);

        new SerialSettings().ApplyTo(e);
        Assert.Empty(e.Options);
    }

    [Theory]
    [InlineData("COM3", true)]
    [InlineData("/dev/ttyUSB0", true)]
    [InlineData("/dev/tty.usbserial-1410", true)]
    [InlineData("-COM1", false)]
    [InlineData("COM1 & calc", false)]
    [InlineData("/dev/../etc/passwd", false)]
    [InlineData("", false)]
    public void Serial_port_names_are_validated(string name, bool valid) => Assert.Equal(valid, SerialSettings.IsValidPortName(name));

    [Fact]
    public void Every_type_has_a_display_name()
    {
        foreach (var t in Enum.GetValues<ConnectionType>()) Assert.NotEqual("Unbekannt", ConnectionTypeInfo.DisplayName(t));
        Assert.Equal("Unbekannt", ConnectionTypeInfo.DisplayName(ConnectionTypeInfo.Unknown));
    }
}
