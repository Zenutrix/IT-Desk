using System.Text;
using ITDesk.Core.Import;
using Xunit;

namespace ITDesk.Core.Tests;

/// <summary>RDM-Import: nur lesen, Vorschau mit Problemen, nichts Ausführbares oder Verschleiertes übernehmen.</summary>
public class RdmImportTests
{
    private static RdmImportResult Read(string xml) => RdmImport.Read(new MemoryStream(Encoding.UTF8.GetBytes(xml)));

    private static string Export(string connections) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <RDMExport>
          <Connections>
        {connections}
          </Connections>
          <DatabaseID>0b21895f-dfb7-4135-b4bc-108261313820</DatabaseID>
          <Version>2</Version>
        </RDMExport>
        """;

    // Aufbau wie die Testdatei aus RDM 2025.2 (erfundene Werte).
    private const string Sample = """
        <Connection>
          <Url>10.10.10.10</Url>
          <AppVersion>2025.2</AppVersion>
          <ConnectionType>RDPConfigured</ConnectionType>
          <Group>TEST</Group>
          <ID>32e3e261-7721-4462-a61f-6706ccc82106</ID>
          <Name>RDP TEST</Name>
          <OpenEmbedded>true</OpenEmbedded>
        </Connection>
        <Connection>
          <AppVersion>2025.2</AppVersion>
          <ConnectionType>SSHShell</ConnectionType>
          <Group>TEST</Group>
          <ID>b06f4b22-1ac2-4717-94c2-8991f07f121c</ID>
          <Name>SSH_TEST</Name>
          <OpenEmbedded>true</OpenEmbedded>
          <Terminal>
            <Host>6546156</Host>
            <PrivateKeyPromptForPassPhrase>false</PrivateKeyPromptForPassPhrase>
          </Terminal>
          <TerminalMac />
        </Connection>
        <Connection>
          <AppVersion>2025.2</AppVersion>
          <ConnectionType>Group</ConnectionType>
          <Group>TEST</Group>
          <ID>c3c477d6-3d7d-4734-9ba6-02694abee30a</ID>
          <Name>TEST</Name>
        </Connection>
        """;

    [Fact]
    public void Testdatei_wird_vollstaendig_erkannt()
    {
        var r = Read(Export(Sample));
        Assert.True(r.CanImport);
        Assert.Empty(r.FileIssues);
        Assert.Equal(["TEST"], r.FolderPaths);
        Assert.Equal(2, r.Items.Count);

        var rdp = r.Items.Single(i => i.Name == "RDP TEST");
        Assert.Equal(ImportStatus.Ok, rdp.Status);
        Assert.Equal(ConnectionType.Rdp, rdp.Entry!.Type);
        Assert.Equal("10.10.10.10", rdp.Entry.Host);
        Assert.Equal("TEST", rdp.FolderPath);
        Assert.False(rdp.Entry.RdpExternal);

        var ssh = r.Items.Single(i => i.Name == "SSH_TEST");
        Assert.Equal(ConnectionType.Ssh, ssh.Entry!.Type);
        Assert.Equal("6546156", ssh.Entry.Host);
        Assert.Equal(ImportStatus.Ok, ssh.Status);
    }

    [Fact]
    public void Verschachtelte_Ordner_Port_und_extern()
    {
        var r = Read(Export("""
            <Connection><ConnectionType>RDPConfigured</ConnectionType><Name>srv</Name><Group>Kunde A\Standort 1</Group>
              <Url>srv01.beispiel.test:3390</Url><OpenEmbedded>false</OpenEmbedded></Connection>
            <Connection><ConnectionType>SSHShell</ConnectionType><Name>ext</Name>
              <Terminal><Host>ssh.beispiel.test</Host><Port>2222</Port><Username>root</Username></Terminal><OpenEmbedded>false</OpenEmbedded></Connection>
            """));
        Assert.Equal(["Kunde A", @"Kunde A\Standort 1"], r.FolderPaths);
        var rdp = r.Items[0];
        Assert.Equal(@"Kunde A\Standort 1", rdp.FolderPath);
        Assert.Equal("srv01.beispiel.test", rdp.Entry!.Host);
        Assert.Equal(3390, rdp.Entry.Port);
        Assert.True(rdp.Entry.RdpExternal);
        var ssh = r.Items[1];
        Assert.Equal(2222, ssh.Entry!.Port);
        Assert.Equal("root", ssh.Entry.Username);
        Assert.True(ssh.Entry.GetBool(EntryOptions.LaunchExternal));
        Assert.Equal("", ssh.FolderPath);
    }

    [Fact]
    public void Klartext_Passwort_wird_uebernommen_verschleiertes_nicht()
    {
        var r = Read(Export("""
            <Connection><ConnectionType>RDPConfigured</ConnectionType><Name>a</Name><Url>a.test</Url>
              <RDP><UserName>admin</UserName><Domain>FIRMA</Domain><Password>Test123!</Password></RDP></Connection>
            <Connection><ConnectionType>RDPConfigured</ConnectionType><Name>b</Name><Url>b.test</Url>
              <RDP><UserName>admin</UserName><SafePassword>QUJDREVGR0g=</SafePassword></RDP></Connection>
            """));
        var a = r.Items[0];
        Assert.Equal("Test123!", a.Password);
        Assert.Equal("admin", a.Entry!.Username);
        Assert.Equal("FIRMA", a.Entry.Domain);
        Assert.Equal(ImportStatus.Ok, a.Status);

        var b = r.Items[1];
        Assert.Null(b.Password);
        Assert.Equal(ImportStatus.Partial, b.Status);
        Assert.Contains(b.Issues, i => i.Contains("Passwort"));
        // Werte unbekannter oder geheimer Felder tauchen nie im Bericht auf.
        Assert.DoesNotContain(r.Items.SelectMany(i => i.Issues), i => i.Contains("QUJDREVGR0g=") || i.Contains("Test123!"));
    }

    [Fact]
    public void Ausfuehrbares_wird_nicht_uebernommen_sondern_gemeldet()
    {
        var r = Read(Export("""
            <Connection><ConnectionType>SSHShell</ConnectionType><Name>s</Name><Terminal><Host>h.test</Host></Terminal>
              <Events><BeforeConnectionCommand>calc.exe</BeforeConnectionCommand></Events></Connection>
            """));
        var s = r.Items.Single();
        Assert.Equal(ImportStatus.Partial, s.Status);
        Assert.Contains(s.Issues, i => i.Contains("Ausführbar") && i.Contains("BeforeConnectionCommand"));
        Assert.DoesNotContain(s.Issues, i => i.Contains("calc.exe"));
        Assert.DoesNotContain("calc.exe", s.Entry!.Notes ?? "");
    }

    [Fact]
    public void Unbekannter_Typ_wird_uebersprungen_unbekannte_Felder_gemeldet()
    {
        var r = Read(Export("""
            <Connection><ConnectionType>SomethingNew</ConnectionType><Name>x</Name></Connection>
            <Connection><ConnectionType>VNC</ConnectionType><Name>v</Name><Url>v.test</Url><FancyOption>yes</FancyOption><Off>false</Off></Connection>
            """));
        var x = r.Items[0];
        Assert.Equal(ImportStatus.Skipped, x.Status);
        Assert.Null(x.Entry);
        Assert.Contains(x.Issues, i => i.Contains("SomethingNew"));
        var v = r.Items[1];
        Assert.Equal(ImportStatus.Partial, v.Status);
        Assert.Contains(v.Issues, i => i.Contains("FancyOption"));
        Assert.DoesNotContain(v.Issues, i => i.Contains("Off")); // Standardwerte (false/0/leer) sind kein Verlust
    }

    [Fact]
    public void Ungueltiger_Host_wird_markiert()
    {
        var r = Read(Export("""<Connection><ConnectionType>RDPConfigured</ConnectionType><Name>r</Name><Url>bad host;rm -rf</Url></Connection>"""));
        var i = r.Items.Single();
        Assert.Equal(ImportStatus.Partial, i.Status);
        Assert.Null(i.Entry!.Host);
        Assert.Contains(i.Issues, t => t.Contains("Host"));
    }

    [Theory]
    [InlineData("kein xml")]
    [InlineData("<?xml version=\"1.0\"?><Andere/>")]
    [InlineData("<RDMExport><Data>dGhpcyBpcyBlbmNyeXB0ZWQ=</Data></RDMExport>")]
    public void Fremde_oder_verschluesselte_Datei_wird_abgelehnt(string content)
    {
        var r = Read(content);
        Assert.False(r.CanImport);
        Assert.NotEmpty(r.FileIssues);
        Assert.Empty(r.Items);
    }

    [Fact]
    public void Dtd_und_externe_Entitaeten_werden_abgelehnt()
    {
        var r = Read("""
            <?xml version="1.0"?>
            <!DOCTYPE RDMExport [<!ENTITY x SYSTEM "file:///c:/windows/win.ini">]>
            <RDMExport><Connections><Connection><ConnectionType>SSHShell</ConnectionType><Name>&x;</Name></Connection></Connections></RDMExport>
            """);
        Assert.False(r.CanImport);
        Assert.Empty(r.Items);
    }

    [Fact]
    public void Zu_grosse_Datei_wird_abgelehnt()
    {
        var path = Path.GetTempFileName();
        try
        {
            using (var f = File.OpenWrite(path)) f.SetLength(RdmImport.MaxFileBytes + 1);
            var r = RdmImport.ReadFile(path);
            Assert.False(r.CanImport);
            Assert.Contains(r.FileIssues, i => i.Contains("groß"));
        }
        finally { File.Delete(path); }
    }
}
