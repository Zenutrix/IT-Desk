using ITDesk.Protocols.Ftp;
using ITDesk.Protocols.Ssh;
using Xunit;

namespace ITDesk.Core.Tests;

/// <summary>Fortsetzen abgebrochener Übertragungen und Rechte über SCP-Rückfall und FTP.</summary>
public sealed class PartialTransferTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("itdesk-part-").FullName;
    private string Target => Path.Combine(_dir, "datei.bin");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void Download_setzt_bei_passender_Teildatei_fort()
    {
        Assert.Equal(0, PartialTransfer.DownloadOffset(Target, 100)); // keine Teildatei
        File.WriteAllBytes(PartialTransfer.PartPath(Target), new byte[40]);
        Assert.Equal(40, PartialTransfer.DownloadOffset(Target, 100));
        Assert.Equal(0, PartialTransfer.DownloadOffset(Target, null)); // Größe unbekannt: neu laden
        Assert.Equal(0, PartialTransfer.DownloadOffset(Target, 30));   // Teil größer als Quelle: Datei hat sich geändert
    }

    [Fact]
    public void Teildatei_wird_angehaengt_und_am_Ende_umbenannt()
    {
        File.WriteAllBytes(PartialTransfer.PartPath(Target), [1, 2]);
        using (var fs = PartialTransfer.OpenPart(Target, 2)) fs.Write([3, 4]);
        PartialTransfer.Complete(Target);
        Assert.Equal([1, 2, 3, 4], File.ReadAllBytes(Target));
        Assert.False(File.Exists(PartialTransfer.PartPath(Target)));

        File.WriteAllBytes(PartialTransfer.PartPath(Target), [9, 9, 9]);
        using (var fs = PartialTransfer.OpenPart(Target, 0)) fs.Write([5]); // Offset 0: neu beginnen
        PartialTransfer.Complete(Target);
        Assert.Equal([5], File.ReadAllBytes(Target));
    }

    [Fact]
    public void Fertige_Datei_wird_beim_Fortsetzen_uebersprungen()
    {
        File.WriteAllBytes(Target, new byte[10]);
        Assert.True(PartialTransfer.IsComplete(Target, 10));
        Assert.False(PartialTransfer.IsComplete(Target, 11));
        File.WriteAllBytes(PartialTransfer.PartPath(Target), new byte[3]);
        Assert.False(PartialTransfer.IsComplete(Target, 10)); // Teildatei vorhanden: nicht fertig
    }

    [Fact]
    public void Upload_setzt_nur_bei_kleinerer_entfernter_Datei_fort()
    {
        Assert.Equal(0, PartialTransfer.UploadOffset(100, null));
        Assert.Equal(40, PartialTransfer.UploadOffset(100, 40));
        Assert.Equal(100, PartialTransfer.UploadOffset(100, 100)); // schon vollständig
        Assert.Equal(0, PartialTransfer.UploadOffset(100, 150));
    }

    [Fact]
    public void Teildateien_eines_Ordners_werden_aufgeraeumt()
    {
        var sub = Directory.CreateDirectory(Path.Combine(_dir, "sub")).FullName;
        File.WriteAllBytes(Path.Combine(sub, "a.txt" + PartialTransfer.Suffix), [1]);
        File.WriteAllBytes(Path.Combine(sub, "b.txt"), [1]);
        PartialTransfer.DiscardAll(_dir);
        Assert.False(File.Exists(Path.Combine(sub, "a.txt" + PartialTransfer.Suffix)));
        Assert.True(File.Exists(Path.Combine(sub, "b.txt")));
    }

    [Fact]
    public void Scp_Befehle_fuer_Rechte_und_Fortsetzen()
    {
        Assert.Equal("chmod 644 -- '/srv/a b'", ShellFileSession.ChmodCommand("/srv/a b", Convert.ToInt16("644", 8)));
        Assert.Equal("chmod 4755 -- '/x'", ShellFileSession.ChmodCommand("/x", Convert.ToInt16("4755", 8)));
        Assert.Equal("tail -c +41 -- '/x'", ShellFileSession.ReadFromCommand("/x", 40));
        Assert.Equal("cat -- '/x'", ShellFileSession.ReadFromCommand("/x", 0));
    }

    [Fact]
    public void Ftp_Rechte_ueber_SITE_CHMOD()
    {
        Assert.Equal("SITE CHMOD 755 /pub/a b", FtpSession.ChmodCommand("/pub/a b", Convert.ToInt16("755", 8)));
        Assert.Throws<FtpException>(() => FtpSession.ChmodCommand("/x\r\nDELE /y", 0x1A4));
    }
}
