using System.Text;
using ITDesk.Core.Import;
using Xunit;

namespace ITDesk.Core.Tests;

/// <summary>Passwörter aus dem CSV-Export von RDM den Einträgen aus der .rdm zuordnen (nur erfundene Werte).</summary>
public class RdmCredentialCsvTests
{
    private const string Header = "ConnectionType,ConnectionSubType,SubMode,Name,Group,Description,Keywords,Expiration,Parent,Host,Port,CredentialUserName,CredentialDomain,CredentialPassword,OpenInConsole,WebUrl";

    private static RdmCsvResult Csv(string text) => RdmCredentialCsv.Read(new MemoryStream(Encoding.UTF8.GetBytes(text)));

    private static RdmImportResult Rdm(string connections) => RdmImport.Read(new MemoryStream(Encoding.UTF8.GetBytes($"""
        <?xml version="1.0" encoding="utf-8"?>
        <RDMExport><Connections>
        {connections}
        </Connections><Version>2</Version></RDMExport>
        """)));

    private const string RdpWithSafePassword = """
        <Connection><Url>rdp.test</Url><ConnectionType>RDPConfigured</ConnectionType><Group>Kunde\Netz</Group>
          <ID>11111111-2222-3333-4444-555555555555</ID><Name>Server A</Name>
          <RDP><SafePassword>AAAAAAAAAAAAAAAAAAAAAA==</SafePassword></RDP></Connection>
        """;

    [Fact]
    public void Liest_Spalten_ueber_Kopfzeile_mit_Anfuehrungszeichen_und_Umlauten()
    {
        var r = Csv(Header + "\r\n" +
            "RDP (Microsoft Remote Desktop),,0,\"Server, A\",Kunde\\Netz,,,,,rdp.test,3389,ADMIN,DOMÄNE,\"p\"\"w,1\",Nein,rdm://open?DataSource=x&Session=11111111-2222-3333-4444-555555555555\r\n");
        Assert.Null(r.Issue);
        var c = Assert.Single(r.Credentials);
        Assert.Equal("Server, A", c.Name);
        Assert.Equal(@"Kunde\Netz", c.Group);
        Assert.Equal("ADMIN", c.UserName);
        Assert.Equal("DOMÄNE", c.Domain);
        Assert.Equal("p\"w,1", c.Password);
        Assert.Equal(Guid.Parse("11111111-2222-3333-4444-555555555555"), c.Id);
    }

    [Fact]
    public void Ordnerzeilen_und_Zeilen_ohne_Zugangsdaten_werden_ignoriert()
    {
        var r = Csv(Header + "\nOrdner,,0,Kunde,Kunde,,,,,,,,,,,\nSSH Terminal,,0,s,Kunde,,,,,h,,,,,,\n");
        Assert.Empty(r.Credentials);
    }

    [Fact]
    public void Fremde_CSV_wird_abgelehnt()
    {
        Assert.NotNull(Csv("a,b,c\n1,2,3\n").Issue);
        Assert.NotNull(Csv("").Issue);
    }

    [Fact]
    public void Zuordnung_ueber_ID_setzt_Passwort_und_entfernt_Meldung()
    {
        var import = Rdm(RdpWithSafePassword);
        Assert.Equal(ImportStatus.Partial, import.Items[0].Status);
        var csv = Csv(Header + "\nRDP,,0,Anders benannt,Woanders,,,,,rdp.test,,admin,DOM,geheim,,rdm://open?Session=11111111-2222-3333-4444-555555555555\n");

        var m = RdmCredentialCsv.Merge(import, csv.Credentials);

        Assert.Equal(1, m.Passwords);
        var item = import.Items[0];
        Assert.Equal("geheim", item.Password);
        Assert.Equal("admin", item.Entry!.Username);
        Assert.Equal("DOM", item.Entry!.Domain);
        Assert.Equal(ImportStatus.Ok, item.Status);
    }

    [Fact]
    public void Ohne_ID_nur_eindeutig_ueber_Ordner_und_Name()
    {
        var import = Rdm("""
            <Connection><Url>a.test</Url><ConnectionType>RDPConfigured</ConnectionType><Group>K</Group><Name>Doppelt</Name></Connection>
            <Connection><Url>b.test</Url><ConnectionType>RDPConfigured</ConnectionType><Group>K</Group><Name>Doppelt</Name></Connection>
            <Connection><Url>c.test</Url><ConnectionType>RDPConfigured</ConnectionType><Group>K</Group><Name>Einzeln</Name></Connection>
            """);
        var csv = Csv(Header + "\nRDP,,0,Doppelt,K,,,,,,,u,,pw1,,\nRDP,,0,Einzeln,K,,,,,,,u,,pw2,,\n");

        var m = RdmCredentialCsv.Merge(import, csv.Credentials);

        Assert.Null(import.Items[0].Password);
        Assert.Null(import.Items[1].Password);
        Assert.Equal("pw2", import.Items[2].Password);
        Assert.Equal(1, m.Passwords);
        Assert.Equal(1, m.Unmatched);
    }

    [Fact]
    public void Vorhandene_Werte_aus_der_rdm_werden_nicht_ueberschrieben_und_unsichere_Benutzer_abgelehnt()
    {
        var import = Rdm("""<Connection><Url>a.test</Url><ConnectionType>RDPConfigured</ConnectionType><ID>11111111-2222-3333-4444-555555555555</ID><Name>a</Name><RDP><UserName>rdmuser</UserName></RDP></Connection>""");
        var csv = Csv(Header + "\nRDP,,0,a,,,,,,,,csvuser,,pw,,rdm://open?Session=11111111-2222-3333-4444-555555555555\n");
        RdmCredentialCsv.Merge(import, csv.Credentials);
        Assert.Equal("rdmuser", import.Items[0].Entry!.Username);

        var import2 = Rdm("""<Connection><Url>a.test</Url><ConnectionType>RDPConfigured</ConnectionType><ID>11111111-2222-3333-4444-555555555555</ID><Name>a</Name></Connection>""");
        RdmCredentialCsv.Merge(import2, Csv(Header + "\nRDP,,0,a,,,,,,,,\"bad;user\",,pw,,rdm://open?Session=11111111-2222-3333-4444-555555555555\n").Credentials);
        Assert.Null(import2.Items[0].Entry!.Username);
        Assert.Equal("pw", import2.Items[0].Password);
    }

    [Fact]
    public void Hinweis_ohne_Zugangsdaten_verschwindet_nach_Zuordnung()
    {
        var import = Rdm("""<Connection><Url>a.test</Url><ConnectionType>RDPConfigured</ConnectionType><ID>11111111-2222-3333-4444-555555555555</ID><Name>a</Name></Connection>""");
        Assert.NotEmpty(import.FileNotes);
        RdmCredentialCsv.Merge(import, Csv(Header + "\nRDP,,0,a,,,,,,,,u,,pw,,rdm://open?Session=11111111-2222-3333-4444-555555555555\n").Credentials);
        Assert.Empty(import.FileNotes);
    }
}
